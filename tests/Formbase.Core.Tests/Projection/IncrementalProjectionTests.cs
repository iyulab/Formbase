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
/// Bringing a projection forward must leave what a rebuild would: the same rows, the same recorded
/// skips in the same order. These drive one projector through seeded random histories — new documents,
/// records corrected, retired and brought back, documents that cannot be mapped, values that empty a
/// field — projecting at random points, and after every projection compare its table and skips with a
/// rebuild of the same raw store from nothing. The seeds are fixed so a failure replays.
/// </summary>
public sealed class IncrementalProjectionTests : IDisposable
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

    private Stores InMemory() => new(new InMemoryRawStore(), new InMemoryProjectionStore(), new InMemoryProjectionState());

    private Stores Sqlite()
    {
        var file = new TemporarySqliteFile();
        _files.Add(file);
        return new(new SqliteRawStore(file.Database), new SqliteProjectionStore(file.Database), new SqliteProjectionState(file.Database));
    }

    // The third value is how many documents a window holds: 0 leaves the default, under which every
    // run here is one window; 1 and 3 cut most runs into several, so a record corrected twice between
    // two projections has its documents in different windows.
    public static TheoryData<string, int, int> Histories()
    {
        var data = new TheoryData<string, int, int>();
        foreach (var backend in new[] { "in-memory", "sqlite" })
        {
            foreach (var seed in new[] { 1, 2, 3, 5, 8, 13, 21, 34 })
            {
                data.Add(backend, seed, 0);
                data.Add(backend, seed, 1);
                data.Add(backend, seed, 3);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Histories))]
    public async Task Every_projection_along_a_random_history_equals_a_rebuild(string backend, int seed, int window)
    {
        var stores = backend == "sqlite" ? Sqlite() : InMemory();
        var hints = new InMemoryFieldHintSource();
        hints.Declare(Hints());
        var projector = new Projector(stores.Raw, new HintSchemaProposer(hints), stores.Store, stores.State,
            window: window == 0 ? null : new ProjectionWindow(window, long.MaxValue));
        var random = new Random(seed);
        var keys = Enumerable.Range(0, 6).Select(i => RecordKey.Create($"k{i}")).ToArray();
        var modes = new List<ProjectionMode>();
        var accepted = new List<DocumentId>();

        for (var step = 0; step < 120; step++)
        {
            var roll = random.Next(100);
            if (roll < 12)
            {
                modes.Add((await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken)).Mode);
                await AssertEqualsRebuildAsync(stores, hints, $"{backend} seed {seed} window {window} step {step}");
                continue;
            }

            if (roll is >= 12 and < 18 && accepted.Count > 0)
            {
                // Erased and withdrawn between two projections: the table and the recorded skips stay what a rebuild over the erased stream
                // leaves — of what was projected so far; what was not yet is the next projection's.
                var target = random.Next(2) == 0 ? ErasureTarget.Of(accepted[random.Next(accepted.Count)]) : ErasureTarget.Of(keys[random.Next(keys.Length)]);
                var erased = await stores.Raw.EraseAsync(Qc, target, "asked to", TestContext.Current.CancellationToken);
                (await projector.WithdrawAsync(Qc, [.. erased.Select(d => d.Id)], TestContext.Current.CancellationToken)).Should().BeEmpty();
                if (await stores.State.GetAsync(Qc, TestContext.Current.CancellationToken) is { } at && at.Watermark == await stores.Raw.HeadAsync(Qc, TestContext.Current.CancellationToken))
                {
                    await AssertEqualsRebuildAsync(stores, hints, $"{backend} seed {seed} window {window} erased at step {step}");
                }

                continue;
            }

            var key = roll < 30 ? (RecordKey?)null : keys[random.Next(keys.Length)];
            if (key is { } retired && roll >= 92)
            {
                await stores.Raw.RetireAsync(Qc, DocumentId.New(), retired, TestContext.Current.CancellationToken);
                continue;
            }

            accepted.Add((await stores.Raw.AppendAsync(Qc, DocumentId.New(), DocumentBody.Parse(Body(random, step)), key, TestContext.Current.CancellationToken)).Id);
        }

        modes.Add((await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken)).Mode);
        await AssertEqualsRebuildAsync(stores, hints, $"{backend} seed {seed} window {window} end");
        modes.Skip(1).Should().OnlyContain(m => m == ProjectionMode.Incremental, "nothing about the shape changed after the first run");
    }

    // Mostly good documents; some missing the required field (skipped), some with a value the optional
    // integer column cannot hold (the field is emptied and the row kept).
    private static string Body(Random random, int step) => random.Next(10) switch
    {
        0 => $$"""{"qty":{{step}}}""",
        1 => $$"""{"lot":"L-{{step}}","qty":"many"}""",
        _ => $$"""{"lot":"L-{{step}}","qty":{{step}}}""",
    };

    [Fact]
    public async Task A_backlog_larger_than_a_window_is_recorded_window_by_window()
    {
        var stores = InMemory();
        var hints = new InMemoryFieldHintSource();
        hints.Declare(Hints());
        var state = new RecordingState(stores.State);
        var projector = new Projector(stores.Raw, new HintSchemaProposer(hints), stores.Store, state, window: new ProjectionWindow(2, long.MaxValue));
        await Append(stores, """{"lot":"L-0"}""");
        await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);
        var key = RecordKey.Create("k");
        var appended = new List<StoredDocument>();
        foreach (var lot in new[] { "a", "b", "c", "d", "e" })
        {
            appended.Add(await stores.Raw.AppendAsync(Qc, DocumentId.New(), DocumentBody.Parse($$"""{"lot":"{{lot}}"}"""), key, TestContext.Current.CancellationToken));
        }

        state.Deltas.Clear();
        var result = await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Mode.Should().Be(ProjectionMode.Incremental);
        state.Deltas.Should().Equal(
            [appended[1].Watermark, appended[3].Watermark, appended[4].Watermark],
            "each window is recorded at its last document, and the last at the head the run saw");
        state.Begun.Should().Be(4, "one for the first rebuild... and one before each window that changes the table");
        result.Inserted.Should().Be(3, "the record is written once a window: the result counts rows written, not records standing");
        result.ProjectedWatermark.Should().Be(appended[4].Watermark);
        await AssertEqualsRebuildAsync(stores, hints, "after three windows");
    }

    [Fact]
    public async Task A_window_closes_on_its_bytes_as_well_as_its_count()
    {
        var stores = InMemory();
        var hints = new InMemoryFieldHintSource();
        hints.Declare(Hints());
        var state = new RecordingState(stores.State);
        var body = """{"lot":"0123456789"}""";
        // Room for one body and part of the next, so the second document closes each window.
        var projector = new Projector(stores.Raw, new HintSchemaProposer(hints), stores.Store, state, window: new ProjectionWindow(1000, body.Length + 1));
        await Append(stores, body);
        await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);
        for (var i = 0; i < 4; i++)
        {
            await Append(stores, body);
        }

        state.Deltas.Clear();
        await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        state.Deltas.Should().HaveCount(3, "two windows of two documents, and the empty one that finds the end");
        await AssertEqualsRebuildAsync(stores, hints, "after windows closed by size");
    }

    /// <summary>
    /// A run abandoned between two windows has changed nothing it did not record: the table is whole as
    /// of the last window, and the next run carries on from there.
    /// </summary>
    [Fact]
    public async Task A_run_abandoned_between_two_windows_leaves_a_verified_table_the_next_run_brings_forward()
    {
        var stores = InMemory();
        var hints = new InMemoryFieldHintSource();
        hints.Declare(Hints());
        using var abandon = new CancellationTokenSource();
        var state = new RecordingState(stores.State) { AfterDelta = () => abandon.Cancel() };
        var projector = new Projector(stores.Raw, new HintSchemaProposer(hints), stores.Store, state, window: new ProjectionWindow(2, long.MaxValue));
        await Append(stores, """{"lot":"L-0"}""");
        await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);
        var appended = new List<StoredDocument>();
        for (var i = 1; i <= 5; i++)
        {
            appended.Add(await stores.Raw.AppendAsync(Qc, DocumentId.New(), DocumentBody.Parse($$"""{"lot":"L-{{i}}"}"""), null, TestContext.Current.CancellationToken));
        }

        await FluentActions.Awaiting(() => projector.ProjectAsync(Qc, abandon.Token)).Should().ThrowAsync<OperationCanceledException>();

        var stamp = (await stores.State.GetAsync(Qc, TestContext.Current.CancellationToken))!;
        stamp.Verified.Should().BeTrue("the window it finished was recorded, and nothing after it was begun");
        stamp.Watermark.Should().Be(appended[1].Watermark);
        (await stores.State.ChangePendingAsync(Qc, TestContext.Current.CancellationToken)).Should().BeFalse();
        state.AfterDelta = null;
        (await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken)).Mode.Should().Be(ProjectionMode.Incremental);
        await AssertEqualsRebuildAsync(stores, hints, "after carrying on");
    }

    /// <summary>
    /// A process that dies mid-run cannot mark anything. What it leaves is the word it wrote before
    /// touching the table, and the next run reads that word as a table in doubt.
    /// </summary>
    [Theory]
    [InlineData("in-memory")]
    [InlineData("sqlite")]
    public async Task A_run_whose_process_died_while_it_changed_the_table_is_rebuilt_by_the_next_run(string backend)
    {
        var stores = backend == "sqlite" ? Sqlite() : InMemory();
        var hints = new InMemoryFieldHintSource();
        hints.Declare(Hints());
        var dying = new DyingReplaceStore(stores.Store);
        var key = RecordKey.Create("k");
        await Append(stores, """{"lot":"L-1"}""", key);
        await new Projector(stores.Raw, new HintSchemaProposer(hints), stores.Store, stores.State).ProjectAsync(Qc, TestContext.Current.CancellationToken);
        await Append(stores, """{"lot":"L-1 corrected"}""", key);

        // The run removes the record's row and the process is gone before the row is written again:
        // no catch block runs, so nothing after the removal reaches the state.
        var died = new Projector(stores.Raw, new HintSchemaProposer(hints), dying, new DeafState(stores.State));
        await FluentActions.Awaiting(() => died.ProjectAsync(Qc)).Should().ThrowAsync<ProcessGone>();
        (await stores.Store.QueryAsync(Table, new QuerySpec(), TestContext.Current.CancellationToken)).Should().BeEmpty("the row was removed and never written again");
        (await stores.State.GetAsync(Qc, TestContext.Current.CancellationToken))!.Verified.Should().BeTrue("the dead run could not say otherwise");
        (await stores.State.ChangePendingAsync(Qc, TestContext.Current.CancellationToken)).Should().BeTrue();

        // A host starting after it marks what was left mid-change...
        (await stores.State.MarkInterruptedUnverifiedAsync(TestContext.Current.CancellationToken)).Should().Equal(Qc);
        (await stores.State.GetAsync(Qc, TestContext.Current.CancellationToken))!.Verified.Should().BeFalse();

        // ...and the next run rebuilds.
        var next = await new Projector(stores.Raw, new HintSchemaProposer(hints), stores.Store, stores.State).ProjectAsync(Qc, TestContext.Current.CancellationToken);
        next.Mode.Should().Be(ProjectionMode.Rebuild);
        await AssertEqualsRebuildAsync(stores, hints, $"{backend} after the dead run");
    }

    [Fact]
    public async Task A_run_that_finds_a_change_left_pending_rebuilds_even_before_any_host_marked_it()
    {
        var stores = InMemory();
        var hints = new InMemoryFieldHintSource();
        hints.Declare(Hints());
        var projector = new Projector(stores.Raw, new HintSchemaProposer(hints), stores.Store, stores.State);
        await Append(stores, """{"lot":"L-1"}""");
        await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);
        await stores.State.BeginChangeAsync(Qc, TestContext.Current.CancellationToken);

        (await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken)).Mode.Should().Be(ProjectionMode.Rebuild);
        (await stores.State.ChangePendingAsync(Qc, TestContext.Current.CancellationToken)).Should().BeFalse("the rebuild recorded how it ended");
        (await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken)).Mode.Should().Be(ProjectionMode.Incremental);
    }

    [Fact]
    public async Task A_changed_declaration_rebuilds_and_the_runs_after_it_bring_it_forward()
    {
        var stores = InMemory();
        var hints = new InMemoryFieldHintSource();
        hints.Declare(Hints());
        var projector = new Projector(stores.Raw, new HintSchemaProposer(hints), stores.Store, stores.State);
        await Append(stores, """{"lot":"L-1","qty":1,"note":"a"}""");
        await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        hints.Declare(Hints(new FieldHint("note", ColumnType.Text, Nullable: true)));
        await Append(stores, """{"lot":"L-2","qty":2,"note":"b"}""");
        var redeclared = await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);
        await Append(stores, """{"lot":"L-3","qty":3,"note":"c"}""");
        var next = await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        redeclared.Mode.Should().Be(ProjectionMode.Rebuild);
        next.Mode.Should().Be(ProjectionMode.Incremental);
        await AssertEqualsRebuildAsync(stores, hints, "after redeclaring");
    }

    [Fact]
    public async Task A_stamp_whose_skips_carry_no_keys_rebuilds()
    {
        var stores = InMemory();
        var hints = new InMemoryFieldHintSource();
        hints.Declare(Hints());
        var projector = new Projector(stores.Raw, new HintSchemaProposer(hints), stores.Store, stores.State);
        await Append(stores, """{"lot":"L-1"}""");
        await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);
        var recorded = (await stores.State.GetAsync(Qc, TestContext.Current.CancellationToken))!;
        // What a state written before skips carried keys reads back as.
        await stores.State.SetProjectedAsync(Qc, recorded with { SkipsCurrent = false }, [], [], TestContext.Current.CancellationToken);

        (await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken)).Mode.Should().Be(ProjectionMode.Rebuild);
        (await stores.State.GetAsync(Qc, TestContext.Current.CancellationToken))!.SkipsCurrent.Should().BeTrue();
    }

    [Fact]
    public async Task A_failed_incremental_run_leaves_the_table_unverified_and_the_next_run_rebuilds_it()
    {
        var stores = InMemory();
        var hints = new InMemoryFieldHintSource();
        hints.Declare(Hints());
        var failing = new FailingReplaceStore(stores.Store);
        var projector = new Projector(stores.Raw, new HintSchemaProposer(hints), failing, stores.State);
        var key = RecordKey.Create("k");
        await Append(stores, """{"lot":"L-1"}""", key);
        await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);
        await Append(stores, """{"lot":"L-1 corrected"}""", key);

        failing.Fail = true;
        await FluentActions.Awaiting(() => projector.ProjectAsync(Qc)).Should().ThrowAsync<InvalidOperationException>();
        failing.Fail = false;

        (await stores.State.GetAsync(Qc, TestContext.Current.CancellationToken))!.Verified.Should().BeFalse(
            "the table holds part of a run, and a stamp still claiming it fresh would serve it");
        (await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken)).Mode.Should().Be(ProjectionMode.Rebuild);
        await AssertEqualsRebuildAsync(stores, hints, "after recovering");
    }

    /// <summary>
    /// A caller that gives up on a run (a closed connection, a timeout) cancels it. Once the run has begun
    /// removing rows, the table is the last projection minus those rows, and a stamp left as it was would
    /// serve it as merely stale.
    /// </summary>
    [Fact]
    public async Task A_run_abandoned_while_it_changes_the_table_leaves_it_unverified_and_the_next_run_rebuilds_it()
    {
        var stores = InMemory();
        var hints = new InMemoryFieldHintSource();
        hints.Declare(Hints());
        var failing = new FailingReplaceStore(stores.Store);
        var projector = new Projector(stores.Raw, new HintSchemaProposer(hints), failing, stores.State);
        var key = RecordKey.Create("k");
        await Append(stores, """{"lot":"L-1"}""", key);
        await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);
        await Append(stores, """{"lot":"L-1 corrected"}""", key);

        failing.Abandon = true;
        await FluentActions.Awaiting(() => projector.ProjectAsync(Qc)).Should().ThrowAsync<OperationCanceledException>();
        failing.Abandon = false;

        (await RowsAsync(stores.Store)).Should().BeEmpty("the abandoned run removed the record's row and did not write it again");
        (await stores.State.GetAsync(Qc, TestContext.Current.CancellationToken))!.Verified.Should().BeFalse(
            "a stamp still naming the last projection would serve a table that has lost a record");
        (await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken)).Mode.Should().Be(ProjectionMode.Rebuild);
        await AssertEqualsRebuildAsync(stores, hints, "after recovering");
    }

    [Fact]
    public async Task A_run_abandoned_before_it_changed_the_table_leaves_the_projection_as_it_was()
    {
        var stores = InMemory();
        var hints = new InMemoryFieldHintSource();
        hints.Declare(Hints());
        var projector = new Projector(stores.Raw, new HintSchemaProposer(hints), stores.Store, stores.State);
        await Append(stores, """{"lot":"L-1"}""");
        await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);
        var before = await stores.State.GetAsync(Qc, TestContext.Current.CancellationToken);
        await Append(stores, """{"lot":"L-2"}""");

        using var gone = new CancellationTokenSource();
        await gone.CancelAsync();
        await FluentActions.Awaiting(() => projector.ProjectAsync(Qc, gone.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await stores.State.GetAsync(Qc, TestContext.Current.CancellationToken)).Should().Be(before, "nothing was changed, so nothing is in doubt");
        (await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken)).Mode.Should().Be(ProjectionMode.Incremental);
    }

    /// <summary>A rebuild empties the table first, so one abandoned at any point after that has left it short.</summary>
    [Fact]
    public async Task A_rebuild_abandoned_after_it_emptied_the_table_reports_not_projected()
    {
        var stores = InMemory();
        var hints = new InMemoryFieldHintSource();
        hints.Declare(Hints());
        var failing = new FailingReplaceStore(stores.Store);
        var projector = new Projector(stores.Raw, new HintSchemaProposer(hints), failing, stores.State);
        await Append(stores, """{"lot":"L-1"}""");
        await Append(stores, """{"lot":"L-2"}""");
        await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);
        hints.Declare(Hints(new FieldHint("note", ColumnType.Text, Nullable: true)));

        failing.Abandon = true;
        await FluentActions.Awaiting(() => projector.ProjectAsync(Qc)).Should().ThrowAsync<OperationCanceledException>();
        failing.Abandon = false;

        (await RowsAsync(stores.Store)).Should().BeEmpty("the rebuild emptied the table and was abandoned before refilling it");
        (await stores.State.GetAsync(Qc, TestContext.Current.CancellationToken)).Should().BeNull(
            "a stamp left behind would pass the emptied table as the last projection");
        (await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken)).Mode.Should().Be(ProjectionMode.Rebuild);
        await AssertEqualsRebuildAsync(stores, hints, "after recovering");
    }

    [Fact]
    public async Task A_run_that_finds_the_stamp_moved_under_it_leaves_the_table_to_a_rebuild()
    {
        var stores = InMemory();
        var hints = new InMemoryFieldHintSource();
        hints.Declare(Hints());
        var racing = new RacingState(stores.State);
        var projector = new Projector(stores.Raw, new HintSchemaProposer(hints), stores.Store, racing);
        await Append(stores, """{"lot":"L-1"}""");
        await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);
        await Append(stores, """{"lot":"L-2"}""");

        // Another process brings the projection forward between this run's read and its write.
        racing.MoveStampBeforeNextDelta = true;
        await FluentActions.Awaiting(() => projector.ProjectAsync(Qc)).Should().ThrowAsync<InvalidOperationException>();

        (await stores.State.GetAsync(Qc, TestContext.Current.CancellationToken))!.Verified.Should().BeFalse();
        (await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken)).Mode.Should().Be(ProjectionMode.Rebuild);
        await AssertEqualsRebuildAsync(stores, hints, "after the race");
    }

    [Fact]
    public async Task Runs_of_one_form_type_in_one_process_do_not_overlap()
    {
        var stores = InMemory();
        var hints = new InMemoryFieldHintSource();
        hints.Declare(Hints());
        var projector = new Projector(stores.Raw, new HintSchemaProposer(hints), stores.Store, stores.State);
        await Append(stores, """{"lot":"L-0"}""");
        await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);
        for (var n = 1; n <= 20; n++)
        {
            await Append(stores, $$"""{"lot":"L-{{n}}"}""");
        }

        var runs = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => projector.ProjectAsync(Qc), TestContext.Current.CancellationToken)));

        runs.Sum(r => r.Inserted).Should().Be(20, "each new document is read by exactly one of the runs");
        await AssertEqualsRebuildAsync(stores, hints, "after concurrent runs");
    }

    private static Task Append(Stores stores, string json, RecordKey? key = null) =>
        stores.Raw.AppendAsync(Qc, DocumentId.New(), DocumentBody.Parse(json), key, TestContext.Current.CancellationToken);

    /// <summary>The table and both skip lists equal a rebuild of the same raw store from nothing.</summary>
    private static async Task AssertEqualsRebuildAsync(Stores stores, InMemoryFieldHintSource hints, string because)
    {
        var reference = new Stores(stores.Raw, new InMemoryProjectionStore(), new InMemoryProjectionState());
        var rebuilt = await new Projector(reference.Raw, new HintSchemaProposer(hints), reference.Store, reference.State).ProjectAsync(Qc, TestContext.Current.CancellationToken);
        rebuilt.Mode.Should().Be(ProjectionMode.Rebuild);

        (await RowsAsync(stores.Store)).Should().BeEquivalentTo(await RowsAsync(reference.Store), because);
        (await stores.State.GetSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().Equal(
            await reference.State.GetSkipsAsync(Qc, TestContext.Current.CancellationToken), because);
        (await stores.State.GetFieldSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().Equal(
            await reference.State.GetFieldSkipsAsync(Qc, TestContext.Current.CancellationToken), because);
        (await stores.State.GetAsync(Qc, TestContext.Current.CancellationToken)).Should().Be(
            await reference.State.GetAsync(Qc, TestContext.Current.CancellationToken), because);
    }

    // Each row as "column=value" pairs in column order, values in the invariant culture — a set of rows
    // compared regardless of the order a store returns them in or the CLR type it reads a value back as.
    private static async Task<List<string>> RowsAsync(IProjectionStore store) =>
        (await store.QueryAsync(Table, new QuerySpec(Limit: 100_000), TestContext.Current.CancellationToken))
            .Select(row => string.Join("; ", row.OrderBy(c => c.Key, StringComparer.Ordinal)
                .Select(c => $"{c.Key}={Convert.ToString(c.Value, CultureInfo.InvariantCulture)}")))
            .Order(StringComparer.Ordinal)
            .ToList();

    private sealed class FailingReplaceStore(IProjectionStore inner) : IProjectionStore
    {
        public bool Fail { get; set; }

        /// <summary>The caller gives up mid-run: the store's call is cancelled with its work half done.</summary>
        public bool Abandon { get; set; }

        public Task<bool> TableExistsAsync(string tableName, CancellationToken cancellationToken = default) => inner.TableExistsAsync(tableName, cancellationToken);
        public Task DropTableAsync(string tableName, CancellationToken cancellationToken = default) => inner.DropTableAsync(tableName, cancellationToken);
        public Task CreateTableAsync(TableSchema schema, CancellationToken cancellationToken = default) => inner.CreateTableAsync(schema, cancellationToken);
        public Task ShapeTableAsync(TableSchema schema, CancellationToken cancellationToken = default) => inner.ShapeTableAsync(schema, cancellationToken);
        public Task<int> BulkInsertAsync(string tableName, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken = default) =>
            Abandon ? throw new OperationCanceledException("the caller went away mid-run") : inner.BulkInsertAsync(tableName, rows, cancellationToken);

        public async Task<int> ReplaceRowsAsync(string tableName, IReadOnlyCollection<RecordKey> removeKeys, IReadOnlyCollection<DocumentId> removeDocuments, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken = default)
        {
            if (Abandon)
            {
                await inner.ReplaceRowsAsync(tableName, removeKeys, removeDocuments, [], cancellationToken);
                throw new OperationCanceledException("the caller went away mid-run");
            }

            if (!Fail)
            {
                return await inner.ReplaceRowsAsync(tableName, removeKeys, removeDocuments, rows, cancellationToken);
            }

            // Half of the work done, as a store without transactions can leave it: the old rows gone,
            // the new ones not there.
            await inner.ReplaceRowsAsync(tableName, removeKeys, removeDocuments, [], cancellationToken);
            throw new InvalidOperationException("the store went away mid-run");
        }

        public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryAsync(string tableName, QuerySpec spec, CancellationToken cancellationToken = default) => inner.QueryAsync(tableName, spec, cancellationToken);
        public Task<IReadOnlyList<AggregateGroup>> AggregateAsync(string tableName, AggregateSpec spec, CancellationToken cancellationToken = default) => inner.AggregateAsync(tableName, spec, cancellationToken);
    }

    private sealed class ProcessGone : Exception;

    /// <summary>Removes the rows a run asks it to and then stops, as a process killed between the two halves of a replace does.</summary>
    private sealed class DyingReplaceStore(IProjectionStore inner) : IProjectionStore
    {
        public Task<bool> TableExistsAsync(string tableName, CancellationToken cancellationToken = default) => inner.TableExistsAsync(tableName, cancellationToken);
        public Task DropTableAsync(string tableName, CancellationToken cancellationToken = default) => inner.DropTableAsync(tableName, cancellationToken);
        public Task CreateTableAsync(TableSchema schema, CancellationToken cancellationToken = default) => inner.CreateTableAsync(schema, cancellationToken);
        public Task ShapeTableAsync(TableSchema schema, CancellationToken cancellationToken = default) => inner.ShapeTableAsync(schema, cancellationToken);
        public Task<int> BulkInsertAsync(string tableName, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken = default) => inner.BulkInsertAsync(tableName, rows, cancellationToken);

        public async Task<int> ReplaceRowsAsync(string tableName, IReadOnlyCollection<RecordKey> removeKeys, IReadOnlyCollection<DocumentId> removeDocuments, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken = default)
        {
            await inner.ReplaceRowsAsync(tableName, removeKeys, removeDocuments, [], cancellationToken);
            throw new ProcessGone();
        }

        public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryAsync(string tableName, QuerySpec spec, CancellationToken cancellationToken = default) => inner.QueryAsync(tableName, spec, cancellationToken);
        public Task<IReadOnlyList<AggregateGroup>> AggregateAsync(string tableName, AggregateSpec spec, CancellationToken cancellationToken = default) => inner.AggregateAsync(tableName, spec, cancellationToken);
    }

    /// <summary>A state the dead run's cleanup cannot reach: a killed process runs no catch block, so its mark is never written.</summary>
    private sealed class DeafState(IProjectionState inner) : IProjectionState
    {
        public Task<ProjectionStamp?> GetAsync(FormTypeRef type, CancellationToken cancellationToken = default) => inner.GetAsync(type, cancellationToken);
        public Task SetProjectedAsync(FormTypeRef type, ProjectionStamp stamp, IReadOnlyList<ProjectionSkip> skips, IReadOnlyList<ProjectionFieldSkip> fieldSkips, CancellationToken cancellationToken = default) => inner.SetProjectedAsync(type, stamp, skips, fieldSkips, cancellationToken);
        public Task<bool> SetProjectedIfUnchangedAsync(FormTypeRef type, ProjectionStamp? expected, ProjectionStamp stamp, IReadOnlyList<ProjectionSkip> skips, IReadOnlyList<ProjectionFieldSkip> fieldSkips, CancellationToken cancellationToken = default) => inner.SetProjectedIfUnchangedAsync(type, expected, stamp, skips, fieldSkips, cancellationToken);
        public Task<bool> ApplyProjectedDeltaAsync(FormTypeRef type, Watermark expectedWatermark, ProjectionStamp stamp, IReadOnlyCollection<RecordKey> withdrawnKeys, IReadOnlyCollection<DocumentId> withdrawnDocuments, IReadOnlyList<ProjectionSkip> addedSkips, IReadOnlyList<ProjectionFieldSkip> addedFieldSkips, CancellationToken cancellationToken = default) => inner.ApplyProjectedDeltaAsync(type, expectedWatermark, stamp, withdrawnKeys, withdrawnDocuments, addedSkips, addedFieldSkips, cancellationToken);
        public Task<IReadOnlyList<ProjectionSkip>> GetSkipsAsync(FormTypeRef type, CancellationToken cancellationToken = default) => inner.GetSkipsAsync(type, cancellationToken);
        public Task<IReadOnlyList<ProjectionFieldSkip>> GetFieldSkipsAsync(FormTypeRef type, CancellationToken cancellationToken = default) => inner.GetFieldSkipsAsync(type, cancellationToken);
        public Task ClearAsync(FormTypeRef type, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkUnverifiedAsync(FormTypeRef type, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task BeginChangeAsync(FormTypeRef type, CancellationToken cancellationToken = default) => inner.BeginChangeAsync(type, cancellationToken);
        public Task<bool> ChangePendingAsync(FormTypeRef type, CancellationToken cancellationToken = default) => inner.ChangePendingAsync(type, cancellationToken);
        public Task<IReadOnlyList<FormTypeRef>> MarkInterruptedUnverifiedAsync(CancellationToken cancellationToken = default) => inner.MarkInterruptedUnverifiedAsync(cancellationToken);
    }

    /// <summary>Notes the watermark each window was recorded at and how often a change was begun.</summary>
    private sealed class RecordingState(IProjectionState inner) : IProjectionState
    {
        public List<Watermark> Deltas { get; } = [];
        public int Begun { get; private set; }
        public Action? AfterDelta { get; set; }

        public Task<ProjectionStamp?> GetAsync(FormTypeRef type, CancellationToken cancellationToken = default) => inner.GetAsync(type, cancellationToken);
        public Task SetProjectedAsync(FormTypeRef type, ProjectionStamp stamp, IReadOnlyList<ProjectionSkip> skips, IReadOnlyList<ProjectionFieldSkip> fieldSkips, CancellationToken cancellationToken = default) => inner.SetProjectedAsync(type, stamp, skips, fieldSkips, cancellationToken);
        public Task<bool> SetProjectedIfUnchangedAsync(FormTypeRef type, ProjectionStamp? expected, ProjectionStamp stamp, IReadOnlyList<ProjectionSkip> skips, IReadOnlyList<ProjectionFieldSkip> fieldSkips, CancellationToken cancellationToken = default) => inner.SetProjectedIfUnchangedAsync(type, expected, stamp, skips, fieldSkips, cancellationToken);

        public async Task<bool> ApplyProjectedDeltaAsync(FormTypeRef type, Watermark expectedWatermark, ProjectionStamp stamp, IReadOnlyCollection<RecordKey> withdrawnKeys, IReadOnlyCollection<DocumentId> withdrawnDocuments, IReadOnlyList<ProjectionSkip> addedSkips, IReadOnlyList<ProjectionFieldSkip> addedFieldSkips, CancellationToken cancellationToken = default)
        {
            var applied = await inner.ApplyProjectedDeltaAsync(type, expectedWatermark, stamp, withdrawnKeys, withdrawnDocuments, addedSkips, addedFieldSkips, cancellationToken);
            Deltas.Add(stamp.Watermark);
            AfterDelta?.Invoke();
            return applied;
        }

        public Task<IReadOnlyList<ProjectionSkip>> GetSkipsAsync(FormTypeRef type, CancellationToken cancellationToken = default) => inner.GetSkipsAsync(type, cancellationToken);
        public Task<IReadOnlyList<ProjectionFieldSkip>> GetFieldSkipsAsync(FormTypeRef type, CancellationToken cancellationToken = default) => inner.GetFieldSkipsAsync(type, cancellationToken);
        public Task ClearAsync(FormTypeRef type, CancellationToken cancellationToken = default) => inner.ClearAsync(type, cancellationToken);
        public Task MarkUnverifiedAsync(FormTypeRef type, CancellationToken cancellationToken = default) => inner.MarkUnverifiedAsync(type, cancellationToken);

        public Task BeginChangeAsync(FormTypeRef type, CancellationToken cancellationToken = default)
        {
            Begun++;
            return inner.BeginChangeAsync(type, cancellationToken);
        }

        public Task<bool> ChangePendingAsync(FormTypeRef type, CancellationToken cancellationToken = default) => inner.ChangePendingAsync(type, cancellationToken);
        public Task<IReadOnlyList<FormTypeRef>> MarkInterruptedUnverifiedAsync(CancellationToken cancellationToken = default) => inner.MarkInterruptedUnverifiedAsync(cancellationToken);
    }

    private sealed class RacingState(IProjectionState inner) : IProjectionState
    {
        public bool MoveStampBeforeNextDelta { get; set; }

        public Task<ProjectionStamp?> GetAsync(FormTypeRef type, CancellationToken cancellationToken = default) => inner.GetAsync(type, cancellationToken);
        public Task SetProjectedAsync(FormTypeRef type, ProjectionStamp stamp, IReadOnlyList<ProjectionSkip> skips, IReadOnlyList<ProjectionFieldSkip> fieldSkips, CancellationToken cancellationToken = default)
            => inner.SetProjectedAsync(type, stamp, skips, fieldSkips, cancellationToken);

        public async Task<bool> ApplyProjectedDeltaAsync(FormTypeRef type, Watermark expectedWatermark, ProjectionStamp stamp, IReadOnlyCollection<RecordKey> withdrawnKeys, IReadOnlyCollection<DocumentId> withdrawnDocuments, IReadOnlyList<ProjectionSkip> addedSkips, IReadOnlyList<ProjectionFieldSkip> addedFieldSkips, CancellationToken cancellationToken = default)
        {
            if (MoveStampBeforeNextDelta)
            {
                MoveStampBeforeNextDelta = false;
                var current = (await inner.GetAsync(type, cancellationToken))!;
                await inner.ApplyProjectedDeltaAsync(type, current.Watermark, current with { Watermark = stamp.Watermark }, [], [], [], [], cancellationToken);
            }

            return await inner.ApplyProjectedDeltaAsync(type, expectedWatermark, stamp, withdrawnKeys, withdrawnDocuments, addedSkips, addedFieldSkips, cancellationToken);
        }

        public Task<IReadOnlyList<ProjectionSkip>> GetSkipsAsync(FormTypeRef type, CancellationToken cancellationToken = default) => inner.GetSkipsAsync(type, cancellationToken);
        public Task<IReadOnlyList<ProjectionFieldSkip>> GetFieldSkipsAsync(FormTypeRef type, CancellationToken cancellationToken = default) => inner.GetFieldSkipsAsync(type, cancellationToken);
        public Task ClearAsync(FormTypeRef type, CancellationToken cancellationToken = default) => inner.ClearAsync(type, cancellationToken);
        public Task MarkUnverifiedAsync(FormTypeRef type, CancellationToken cancellationToken = default) => inner.MarkUnverifiedAsync(type, cancellationToken);
        public Task BeginChangeAsync(FormTypeRef type, CancellationToken cancellationToken = default) => inner.BeginChangeAsync(type, cancellationToken);
        public Task<bool> ChangePendingAsync(FormTypeRef type, CancellationToken cancellationToken = default) => inner.ChangePendingAsync(type, cancellationToken);
        public Task<IReadOnlyList<FormTypeRef>> MarkInterruptedUnverifiedAsync(CancellationToken cancellationToken = default) => inner.MarkInterruptedUnverifiedAsync(cancellationToken);
    }

    public void Dispose()
    {
        foreach (var file in _files)
        {
            file.Dispose();
        }
    }
}
