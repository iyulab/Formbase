using System.Globalization;
using System.Text.Json;
using Formbase.Core;
using Formbase.Core.Primitives;
using Formbase.Core.Projection;
using Formbase.Core.Query;
using Formbase.Core.Schema;
using Formbase.Postgres;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;

namespace Formbase.Benchmarks;

/// <summary>One row as a reader of the finished table finds it.</summary>
internal sealed record Seen(string Lot, string? Operator, long? Quantity, decimal? Temperature);

/// <summary>Formbase: the documents, and a declaration of what the table is.</summary>
internal sealed class FormbaseWay : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly FormbaseEngine _engine;
    private readonly PostgresFieldHintSource _hints;
    private int _version;

    public FormbaseWay(string connectionString, string morphDbUrl, Guid project)
    {
        var services = new ServiceCollection();
        services.AddFormbaseCore();
        services.AddPostgresRawStore(connectionString);
        services.AddPostgresProjectionState(connectionString);
        services.AddPostgresFieldHints(connectionString);
        services.AddMorphDbProjectionStore(morphDbUrl, project);
        _provider = services.BuildServiceProvider();
        _engine = _provider.GetRequiredService<FormbaseEngine>();
        _hints = _provider.GetRequiredService<PostgresFieldHintSource>();
    }

    public Task AcceptAsync(string form, string json) => _engine.AcceptAsync(FormTypeRef.Create(form), DocumentBody.Parse(json));

    public Task AcceptAsync(string form, IEnumerable<string> batch) =>
        _engine.AcceptManyAsync(FormTypeRef.Create(form), [.. batch.Select(json => IntakeDocument.Accept(DocumentBody.Parse(json)))]);

    public async Task<ProjectionResult> DeclareAndProjectAsync(string form, params FieldHint[] fields)
    {
        await _hints.DeclareAsync(new FormTypeHints(
            FormTypeRef.Create(form), form.Replace('-', '_'), fields, DeclarationVersion: ++_version, Indexes: [new IndexHint(["product"])]));
        return await ProjectAsync(form);
    }

    public Task<ProjectionResult> ProjectAsync(string form) => _engine.ProjectAsync(FormTypeRef.Create(form));

    public async Task<List<Seen>> ReadAllAsync(string form, string quantityColumn)
    {
        var seen = new List<Seen>();
        while (true)
        {
            var page = await _engine.QueryAsync(FormTypeRef.Create(form), new QuerySpec(Limit: 5000, Offset: seen.Count));
            seen.AddRange(page.Rows.Select(row => new Seen(
                (string)row.Fields["lot"]!,
                row.Fields["operator"] as string,
                row.Fields[quantityColumn] is { } q ? Convert.ToInt64(q, CultureInfo.InvariantCulture) : null,
                row.Fields["temperature"] is { } t ? Convert.ToDecimal(t, CultureInfo.InvariantCulture) : null)));
            if (page.Rows.Count < 5000)
            {
                return seen;
            }
        }
    }

    public async Task<int> OfProductAsync(string form, string product) =>
        (await _engine.QueryAsync(FormTypeRef.Create(form), new QuerySpec([FieldFilter.Equal("product", product)], Limit: 1000))).Rows.Count;

    public async Task<int> PerLineAsync(string form) =>
        (await _engine.AggregateAsync(FormTypeRef.Create(form), new AggregateSpec(["line"], Measures: [AggregateMeasure.Average("qty")]))).Groups.Count;

    public ValueTask DisposeAsync() => _provider.DisposeAsync();
}

/// <summary>The two ways an application would do it itself, each in a database of its own.</summary>
internal sealed class SqlWay(string connectionString) : IAsyncDisposable
{
    private readonly NpgsqlDataSource _source = NpgsqlDataSource.Create(connectionString);

    public async Task RunAsync(string sql)
    {
        await using var command = _source.CreateCommand(sql);
        command.CommandTimeout = 0;
        await command.ExecuteNonQueryAsync();
    }

    public async Task<long> ScalarAsync(string sql)
    {
        await using var command = _source.CreateCommand(sql);
        command.CommandTimeout = 0;
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    public async Task<int> CountRowsAsync(string sql, string? product = null)
    {
        await using var command = _source.CreateCommand(sql);
        if (product is not null)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = product });
        }

        await using var reader = await command.ExecuteReaderAsync();
        var rows = 0;
        while (await reader.ReadAsync())
        {
            rows++;
        }

        return rows;
    }

    /// <summary>Documents as they came, into a <c>jsonb</c> column.</summary>
    public async Task KeepAsync(string table, IReadOnlyCollection<string> batch)
    {
        await using var command = _source.CreateCommand($"INSERT INTO {table} (body) SELECT unnest($1)::jsonb");
        command.Parameters.Add(new NpgsqlParameter { Value = batch.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The fields an application knew of when it was written, into columns. What a document carries beside them goes nowhere.</summary>
    public async Task InsertAsync(string table, IReadOnlyCollection<string> batch, params (string Column, string Field, string Type)[] mapping)
    {
        var values = mapping.Select(_ => new string?[batch.Count]).ToArray();
        var row = 0;
        foreach (var json in batch)
        {
            using var report = JsonDocument.Parse(json);
            for (var column = 0; column < mapping.Length; column++)
            {
                values[column][row] = Reports.Text(report.RootElement, mapping[column].Field);
            }

            row++;
        }

        var names = string.Join(", ", mapping.Select(m => m.Column));
        var casts = string.Join(", ", mapping.Select((m, n) => $"v{n}::{m.Type}"));
        var arrays = string.Join(", ", mapping.Select((_, n) => $"${n + 1}"));
        var aliases = string.Join(", ", mapping.Select((_, n) => $"v{n}"));
        await using var command = _source.CreateCommand($"INSERT INTO {table} ({names}) SELECT {casts} FROM unnest({arrays}) AS r({aliases})");
        foreach (var column in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = column, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        }

        await command.ExecuteNonQueryAsync();
    }

    public async Task<List<Seen>> ReadAllAsync(string table)
    {
        await using var command = _source.CreateCommand($"SELECT lot, operator, quantity, temperature FROM {table}");
        await using var reader = await command.ExecuteReaderAsync();
        var seen = new List<Seen>();
        while (await reader.ReadAsync())
        {
            seen.Add(new Seen(
                reader.GetString(0),
                await reader.IsDBNullAsync(1) ? null : reader.GetString(1),
                await reader.IsDBNullAsync(2) ? null : reader.GetInt64(2),
                await reader.IsDBNullAsync(3) ? null : reader.GetDecimal(3)));
        }

        return seen;
    }

    public ValueTask DisposeAsync() => _source.DisposeAsync();
}
