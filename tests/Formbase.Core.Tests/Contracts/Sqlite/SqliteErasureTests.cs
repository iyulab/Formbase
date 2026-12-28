using System.Text;
using Formbase.Core.InMemory;
using Formbase.Core.Ports;
using Formbase.Core.Primitives;
using Formbase.Core.Projection;
using Formbase.Core.Query;
using Formbase.Core.Schema;
using Formbase.Sqlite;
using Microsoft.Data.Sqlite;

namespace Formbase.Core.Tests.Contracts.Sqlite;

/// <summary>Erased content is gone from the bytes of the file and of its log, not only from what is read through them.</summary>
public sealed class SqliteErasureTests : IDisposable
{
    private const string Secret = "zebra-crossing-7741";

    private static readonly FormTypeRef Order = FormTypeRef.Create("order");
    private static readonly RecordKey Key = RecordKey.Create("O-1");

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"formbase-erase-{Guid.NewGuid():N}.db");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <param name="repeats">Above a page's size, the content is on pages of its own, which are freed whole.</param>
    [Theory]
    [InlineData(1)]
    [InlineData(2000)]
    public async Task An_erased_record_is_in_no_byte_of_the_file_or_its_log(int repeats)
    {
        using var database = new SqliteDatabase($"Data Source={_path}");
        var (engine, hints) = Open(database);
        var note = string.Concat(Enumerable.Repeat(Secret, repeats));
        await hints.DeclareAsync(Declaration(ColumnType.Integer), Ct);
        for (var i = 0; i < 50; i++)
        {
            await engine.AcceptAsync(Order, DocumentBody.Parse($$"""{"note":"other {{i}}","qty":1}"""), cancellationToken: Ct);
        }

        // Every way the content comes to be in the file: the raw body, a projected row, the row a correction replaced,
        // a rebuilt table, and the reason recorded for a value that could not be read.
        await engine.AcceptAsync(Order, DocumentBody.Parse($$"""{"note":"{{note}}","qty":"{{Secret}}"}"""), recordKey: Key, cancellationToken: Ct);
        await engine.ProjectAsync(Order, Ct);
        await engine.AcceptAsync(Order, DocumentBody.Parse($$"""{"note":"again {{note}}","qty":"{{Secret}}"}"""), recordKey: Key, cancellationToken: Ct);
        await engine.ProjectAsync(Order, Ct);
        await hints.DeclareAsync(Declaration(ColumnType.Text), Ct);
        await engine.ProjectAsync(Order, Ct);
        FilesHold(Secret).Should().BeTrue("the content was stored");

        var result = await engine.EraseAsync(Order, ErasureTarget.Of(Key), "asked to", Ct);

        result.ProjectionCleared.Should().BeTrue();
        FilesHold(Secret).Should().BeFalse();
        FilesHold("other 49").Should().BeTrue("only the erased record went");
    }

    /// <summary>A reader that began before the erasure keeps the log; repeating the erasure once it is done empties it.</summary>
    [Fact]
    public async Task An_erasure_beside_a_reader_succeeds_and_repeating_it_empties_the_log()
    {
        using var database = new SqliteDatabase($"Data Source={_path}");
        var store = new SqliteRawStore(database);
        await store.AppendAsync(Order, DocumentId.New(), DocumentBody.Parse($$"""{"note":"{{Secret}}"}"""), Key, Ct);

        await using (var reader = new SqliteConnection($"Data Source={_path}"))
        {
            await reader.OpenAsync(Ct);
            await using var transaction = reader.BeginTransaction(deferred: true);
            await using var read = reader.CreateCommand();
            read.Transaction = transaction;
            read.CommandText = "SELECT COUNT(*) FROM fb_raw_documents";
            await read.ExecuteScalarAsync(Ct);

            (await store.EraseAsync(Order, ErasureTarget.Of(Key), "asked to", Ct)).Should().ContainSingle();
            FilesHold(Secret).Should().BeTrue("the reader still sees the file as it was");
        }

        (await store.EraseAsync(Order, ErasureTarget.Of(Key), "asked again", Ct)).Should().ContainSingle();

        FilesHold(Secret).Should().BeFalse();
    }

    private static FormTypeHints Declaration(ColumnType qty) => new(Order, "orders",
        [new FieldHint("note", ColumnType.Text, Nullable: true), new FieldHint("qty", qty, Nullable: true)]);

    private static (FormbaseEngine Engine, SqliteFieldHintSource Hints) Open(SqliteDatabase database)
    {
        var raw = new SqliteRawStore(database);
        var hints = new SqliteFieldHintSource(database);
        var state = new SqliteProjectionState(database);
        var tables = new SqliteProjectionStore(database);
        var proposer = new HintSchemaProposer(hints);
        return (new FormbaseEngine(new IntakeService(raw, hints), raw, new Projector(raw, proposer, tables, state, hints),
            new RecordQuery(raw, proposer, tables, state), state, proposer), hints);
    }

    private bool FilesHold(string text) => new[] { _path, _path + "-wal" }.Where(File.Exists).Any(path =>
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0;
    });

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
        {
            File.Delete(file);
        }
    }
}
