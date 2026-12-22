using System.Globalization;
using Formbase.Core.InMemory;
using Formbase.Core.Ports;
using Formbase.Core.Primitives;
using Formbase.Core.Projection;
using Formbase.Core.Query;
using Formbase.Core.Schema;
using Formbase.Core.Tests.Contracts.Sqlite;
using Formbase.Sqlite;

namespace Formbase.Core.Tests.Projection;

/// <summary>
/// A rebuild rewrites the table it already has, record by record: whoever reads the table while it runs
/// finds every record — as the last projection left it or as this one writes it — and when it is done the
/// table is what a rebuild into an empty store gives.
/// </summary>
public sealed class RebuildInPlaceTests : IDisposable
{
    private static readonly FormTypeRef Qc = FormTypeRef.Create("qc");
    private const string Table = "qc";

    private readonly List<TemporarySqliteFile> _files = [];

    private static FormTypeHints Hints(params FieldHint[] extra) => new(Qc, Table,
    [
        new FieldHint("lot", ColumnType.Text, Nullable: false),
        new FieldHint("qty", ColumnType.Integer, Nullable: true),
        .. extra,
    ]);

    private sealed record Stores(IRawStore Raw, IProjectionStore Store, IProjectionState State);

    private Stores Make(string backend)
    {
        if (backend == "in-memory")
        {
            return new(new InMemoryRawStore(), new InMemoryProjectionStore(), new InMemoryProjectionState());
        }

        var file = new TemporarySqliteFile();
        _files.Add(file);
        return new(new SqliteRawStore(file.Database), new SqliteProjectionStore(file.Database), new SqliteProjectionState(file.Database));
    }

    public static TheoryData<string, int, int> Histories()
    {
        var data = new TheoryData<string, int, int>();
        foreach (var backend in new[] { "in-memory", "sqlite" })
        {
            foreach (var seed in new[] { 1, 2, 3, 5, 8 })
            {
                data.Add(backend, seed, 1);
                data.Add(backend, seed, 4);
                data.Add(backend, seed, 1000);
            }
        }

        return data;
    }

    /// <summary>
    /// Rebuilds at random points of a random history — new documents, records corrected, retired and brought
    /// back, documents the table cannot hold — each over the table the last run left, and each compared with
    /// a rebuild of the same raw store into an empty one.
    /// </summary>
    [Theory]
    [MemberData(nameof(Histories))]
    public async Task A_rebuild_over_the_last_projection_leaves_what_a_rebuild_into_an_empty_store_does(string backend, int seed, int window)
    {
        var stores = Make(backend);
        var hints = new InMemoryFieldHintSource();
        hints.Declare(Hints());
        var projector = new Projector(stores.Raw, new HintSchemaProposer(hints), stores.Store, stores.State, window: new ProjectionWindow(window, long.MaxValue));
        var random = new Random(seed);
        var keys = Enumerable.Range(0, 6).Select(i => RecordKey.Create($"k{i}")).ToArray();

        for (var step = 0; step < 100; step++)
        {
            var roll = random.Next(100);
            if (roll < 12)
            {
                // Nothing recorded: the next run rebuilds, over whatever the table holds.
                await stores.State.ClearAsync(Qc, TestContext.Current.CancellationToken);
                (await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken)).Mode.Should().Be(ProjectionMode.Rebuild);
                await AssertEqualsRebuildAsync(stores, hints, $"{backend} seed {seed} window {window} step {step}");
                continue;
            }

            var key = roll < 30 ? (RecordKey?)null : keys[random.Next(keys.Length)];
            if (key is { } retired && roll >= 92)
            {
                await stores.Raw.RetireAsync(Qc, DocumentId.New(), retired, TestContext.Current.CancellationToken);
                continue;
            }

            var body = random.Next(10) switch
            {
                0 => $$"""{"qty":{{step}}}""",
                1 => $$"""{"lot":"L-{{step}}","qty":"many"}""",
                _ => $$"""{"lot":"L-{{step}}","qty":{{step}}}""",
            };
            await stores.Raw.AppendAsync(Qc, DocumentId.New(), DocumentBody.Parse(body), key, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// The declaration gains a field, so the next run rebuilds, a few documents at a time. After every call
    /// that changes the table, every record is still in it.
    /// </summary>
    [Theory]
    [InlineData("in-memory")]
    [InlineData("sqlite")]
    public async Task A_reader_finds_every_record_while_a_rebuild_rewrites_the_table(string backend)
    {
        var stores = Make(backend);
        var hints = new InMemoryFieldHintSource();
        hints.Declare(Hints());
        var watched = new WatchingStore(stores.Store);
        var projector = new Projector(stores.Raw, new HintSchemaProposer(hints), watched, stores.State, window: new ProjectionWindow(3, long.MaxValue));
        for (var i = 0; i < 20; i++)
        {
            var key = i % 4 == 0 ? (RecordKey?)null : RecordKey.Create($"k{i % 10}");
            await stores.Raw.AppendAsync(Qc, DocumentId.New(), DocumentBody.Parse($$"""{"lot":"L-{{i}}","qty":{{i}},"note":"n{{i}}"}"""), key, TestContext.Current.CancellationToken);
        }

        await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);
        var records = await RecordsAsync(stores.Store);
        records.Should().HaveCount(15, "five unkeyed documents and ten keys");

        hints.Declare(Hints(new FieldHint("note", ColumnType.Text, Nullable: true)));
        watched.Expect = records;
        var result = await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Mode.Should().Be(ProjectionMode.Rebuild);
        watched.Checks.Should().BeGreaterThan(3, "the rebuild changed the table more than once, and each time was looked at");
        watched.Short.Should().BeEmpty("no call left a record out of the table");
        (await stores.Store.QueryAsync(Table, new QuerySpec(Limit: 1000), TestContext.Current.CancellationToken))
            .Select(row => row["note"]).Should().OnlyContain(note => note != null, "every record was written again with the new field");
        await AssertEqualsRebuildAsync(stores, hints, "after the rebuild");
    }

    /// <summary>
    /// A field the declaration requires is added to a table that holds rows: the column is empty in the rows
    /// not yet rewritten, so it is required only once the rebuild has written every record.
    /// </summary>
    [Theory]
    [InlineData("in-memory")]
    [InlineData("sqlite")]
    public async Task A_required_field_added_to_a_projected_table_is_required_once_every_record_is_written(string backend)
    {
        var stores = Make(backend);
        var hints = new InMemoryFieldHintSource();
        hints.Declare(Hints());
        var projector = new Projector(stores.Raw, new HintSchemaProposer(hints), stores.Store, stores.State, window: new ProjectionWindow(2, long.MaxValue));
        for (var i = 0; i < 5; i++)
        {
            await stores.Raw.AppendAsync(Qc, DocumentId.New(), DocumentBody.Parse($$"""{"lot":"L-{{i}}","site":"S{{i}}"}"""), RecordKey.Create($"k{i}"), TestContext.Current.CancellationToken);
        }

        await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);
        hints.Declare(Hints(new FieldHint("site", ColumnType.Text, Nullable: false)));

        var result = await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Mode.Should().Be(ProjectionMode.Rebuild);
        (await stores.Store.QueryAsync(Table, new QuerySpec(Limit: 1000), TestContext.Current.CancellationToken))
            .Select(row => row["site"]).Should().BeEquivalentTo(["S0", "S1", "S2", "S3", "S4"]);
        await AssertEqualsRebuildAsync(stores, hints, "after the required field was added");
    }

    /// <summary>
    /// A form type moves to another table and leaves its rows in the one it had; another form type then
    /// declares that table, requiring a field the rows it finds there do not have. Its projection holds its
    /// own records only.
    /// </summary>
    [Theory]
    [InlineData("in-memory")]
    [InlineData("sqlite")]
    public async Task A_table_another_form_type_left_holds_only_the_records_of_the_one_that_takes_it(string backend)
    {
        var stores = Make(backend);
        var ct = TestContext.Current.CancellationToken;
        var former = FormTypeRef.Create("former");
        var hints = new InMemoryFieldHintSource();
        var projector = new Projector(stores.Raw, new HintSchemaProposer(hints), stores.Store, stores.State);
        hints.Declare(new FormTypeHints(former, Table, [new FieldHint("lot", ColumnType.Text)]));
        for (var i = 0; i < 2_100; i++)
        {
            // More than two pages of leftovers: every third a record of its own, some sharing a key with a record of the new owner.
            await stores.Raw.AppendAsync(former, DocumentId.New(), DocumentBody.Parse($$"""{"lot":"F-{{i}}"}"""), i % 3 == 0 ? null : RecordKey.Create($"k{i}"), ct);
        }

        await projector.ProjectAsync(former, ct);
        hints.Declare(new FormTypeHints(former, "former_moved", [new FieldHint("lot", ColumnType.Text)]));
        await projector.ProjectAsync(former, ct);

        hints.Declare(Hints(new FieldHint("site", ColumnType.Text, Nullable: false)));
        for (var i = 0; i < 5; i++)
        {
            await stores.Raw.AppendAsync(Qc, DocumentId.New(), DocumentBody.Parse($$"""{"lot":"L-{{i}}","site":"S{{i}}"}"""), i == 0 ? null : RecordKey.Create($"k{i}"), ct);
        }

        var result = await projector.ProjectAsync(Qc, ct);

        result.Inserted.Should().Be(5);
        (await stores.Store.QueryAsync(Table, new QuerySpec(Limit: 100_000), ct))
            .Select(row => row["lot"]).Should().BeEquivalentTo(["L-0", "L-1", "L-2", "L-3", "L-4"]);
        await AssertEqualsRebuildAsync(stores, hints, "after taking the table over");
    }

    public void Dispose()
    {
        foreach (var file in _files)
        {
            file.Dispose();
        }
    }

    private static async Task AssertEqualsRebuildAsync(Stores stores, InMemoryFieldHintSource hints, string because)
    {
        var reference = new Stores(stores.Raw, new InMemoryProjectionStore(), new InMemoryProjectionState());
        await new Projector(reference.Raw, new HintSchemaProposer(hints), reference.Store, reference.State).ProjectAsync(Qc, TestContext.Current.CancellationToken);

        (await RowsAsync(stores.Store)).Should().BeEquivalentTo(await RowsAsync(reference.Store), because);
        (await stores.State.GetSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().Equal(
            await reference.State.GetSkipsAsync(Qc, TestContext.Current.CancellationToken), because);
        (await stores.State.GetFieldSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().Equal(
            await reference.State.GetFieldSkipsAsync(Qc, TestContext.Current.CancellationToken), because);
    }

    private static async Task<List<string>> RowsAsync(IProjectionStore store) =>
        (await store.QueryAsync(Table, new QuerySpec(Limit: 100_000), TestContext.Current.CancellationToken))
            .Select(row => string.Join("; ", row.OrderBy(c => c.Key, StringComparer.Ordinal)
                .Select(c => $"{c.Key}={Convert.ToString(c.Value, CultureInfo.InvariantCulture)}")))
            .Order(StringComparer.Ordinal)
            .ToList();

    private static async Task<HashSet<string>> RecordsAsync(IProjectionStore store) =>
        (await store.QueryAsync(Table, new QuerySpec(Limit: 100_000), TestContext.Current.CancellationToken))
            .Select(row => Convert.ToString(row[ProjectionSystemColumns.Record], CultureInfo.InvariantCulture)!)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>Reads the table after every call that changes it, as another reader would, and notes a record missing.</summary>
    private sealed class WatchingStore(IProjectionStore inner) : IProjectionStore
    {
        public HashSet<string>? Expect { get; set; }

        public int Checks { get; private set; }

        public List<string> Short { get; } = [];

        private async Task CheckAsync(string step)
        {
            if (Expect is null)
            {
                return;
            }

            Checks++;
            var present = (await inner.QueryAsync(Table, new QuerySpec(Limit: 100_000), TestContext.Current.CancellationToken))
                .Select(row => Convert.ToString(row[ProjectionSystemColumns.Record], CultureInfo.InvariantCulture)!)
                .ToHashSet(StringComparer.Ordinal);
            Short.AddRange(Expect.Except(present).Select(record => $"{step}: {record}"));
        }

        public Task<bool> TableExistsAsync(string tableName, CancellationToken cancellationToken = default) => inner.TableExistsAsync(tableName, cancellationToken);
        public Task DropTableAsync(string tableName, CancellationToken cancellationToken = default) => inner.DropTableAsync(tableName, cancellationToken);
        public Task CreateTableAsync(TableSchema schema, CancellationToken cancellationToken = default) => inner.CreateTableAsync(schema, cancellationToken);

        public async Task ShapeTableAsync(TableSchema schema, CancellationToken cancellationToken = default)
        {
            await inner.ShapeTableAsync(schema, cancellationToken);
            await CheckAsync("shape");
        }

        public async Task<int> BulkInsertAsync(string tableName, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken = default)
        {
            var inserted = await inner.BulkInsertAsync(tableName, rows, cancellationToken);
            await CheckAsync("insert");
            return inserted;
        }

        public async Task<int> ReplaceRowsAsync(string tableName, IReadOnlyCollection<RecordKey> removeKeys, IReadOnlyCollection<DocumentId> removeDocuments, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken = default)
        {
            var inserted = await inner.ReplaceRowsAsync(tableName, removeKeys, removeDocuments, rows, cancellationToken);
            await CheckAsync("replace");
            return inserted;
        }

        public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryAsync(string tableName, QuerySpec spec, CancellationToken cancellationToken = default) => inner.QueryAsync(tableName, spec, cancellationToken);
        public Task<IReadOnlyList<AggregateGroup>> AggregateAsync(string tableName, AggregateSpec spec, CancellationToken cancellationToken = default) => inner.AggregateAsync(tableName, spec, cancellationToken);
    }
}
