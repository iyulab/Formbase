using System.Globalization;
using System.Text.Json;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections;
using Microsoft.Extensions.Logging.Abstractions;
using Weasel.Postgresql.Tables;

namespace Formbase.Benchmarks;

/// <summary>A report as it came: the whole document is the event, so what the table leaves out is kept.</summary>
internal sealed record Received(JsonElement Report);

/// <summary>One column of the projected table: its name, its PostgreSQL type, and how it is read from a report.</summary>
internal sealed record Read(string Column, string Type, Func<JsonElement, object?> From)
{
    public static Read Text(string column, string field) => new(column, "text", report => Reports.Text(report, field));

    public static Read Date(string column, string field) => new(column, "date", report =>
        Reports.Text(report, field) is { } day ? DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null);

    public static Read Integer(string column, params string[] fields) => new(column, "bigint", report =>
        fields.Select(field => Reports.Text(report, field)).FirstOrDefault(value => value is not null) is { } whole ? long.Parse(whole, CultureInfo.InvariantCulture) : null);

    public static Read Number(string column, string field) => new(column, "numeric", report =>
        decimal.TryParse(Reports.Text(report, field), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null);
}

/// <summary>
/// Marten: each report an event that starts a stream of its own, the table an asynchronous projection the application writes in C#.
/// A form has a schema of its own, so building one form's table never reads another's events.
/// </summary>
internal sealed class MartenWay(string connectionString) : IAsyncDisposable
{
    private readonly Dictionary<string, (DocumentStore Store, IProjectionDaemon Daemon)> _forms = [];

    /// <summary>What shipping the application with this projection does: the store opens with it and the table takes its shape.</summary>
    public async Task ShipAsync(string form, params Read[] columns)
    {
        var store = DocumentStore.For(options =>
        {
            options.Connection(connectionString);
            options.DatabaseSchemaName = form;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.UseSystemTextJsonForSerialization();
            options.Events.AppendMode = EventAppendMode.Quick;
            options.Projections.AsyncMode = DaemonMode.Solo;
            options.Projections.Add(new ReportTable(form, columns), ProjectionLifecycle.Async);
        });
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        var daemon = await store.BuildProjectionDaemonAsync(logger: NullLogger.Instance);
        await CloseAsync(form);
        _forms[form] = (store, daemon);
    }

    public async Task AppendAsync(string form, IReadOnlyCollection<string> batch)
    {
        await using var session = _forms[form].Store.LightweightSession();
        foreach (var json in batch)
        {
            session.Events.StartStream(Guid.CreateVersion7(), new Received(JsonElement.Parse(json)));
        }

        await session.SaveChangesAsync();
    }

    public Task RebuildAsync(string form) => _forms[form].Daemon.RebuildProjectionAsync(ReportTable.ProjectionName, TimeSpan.FromMinutes(30), CancellationToken.None);

    public Task CatchUpAsync(string form) => _forms[form].Daemon.CatchUpAsync(TimeSpan.FromMinutes(30), CancellationToken.None);

    public async ValueTask DisposeAsync()
    {
        foreach (var form in _forms.Keys.ToArray())
        {
            await CloseAsync(form);
        }
    }

    private async Task CloseAsync(string form)
    {
        if (_forms.Remove(form, out var open))
        {
            await open.Daemon.StopAllAsync();
            open.Daemon.Dispose();
            await open.Store.DisposeAsync();
        }
    }

    private sealed class ReportTable : EventProjection
    {
        public const string ProjectionName = "reports";

        private readonly Read[] _columns;
        private readonly string _insert;

        public ReportTable(string schema, Read[] columns)
        {
            _columns = columns;
            Name = ProjectionName;
            var table = new Table($"{schema}.{ProjectionName}");
            table.AddColumn<Guid>("id").AsPrimaryKey();
            foreach (var column in columns)
            {
                table.AddColumn(column.Column, column.Type);
            }

            table.Indexes.Add(new IndexDefinition($"{schema}_reports_product") { Columns = ["product"] });
            SchemaObjects.Add(table);
            Options.DeleteDataInTableOnTeardown(table.Identifier.QualifiedName);
            _insert = $"INSERT INTO {schema}.{ProjectionName} (id, {string.Join(", ", columns.Select(c => c.Column))}) "
                + $"VALUES (?, {string.Join(", ", columns.Select(c => $"?::{c.Type}"))}) ON CONFLICT (id) DO NOTHING";
        }

        public override ValueTask ApplyAsync(IDocumentOperations operations, IEvent e, CancellationToken cancellation)
        {
            if (e.Data is Received received)
            {
                operations.QueueSqlCommand(_insert, [e.StreamId, .. _columns.Select(c => c.From(received.Report) ?? DBNull.Value)]);
            }

            return ValueTask.CompletedTask;
        }
    }
}
