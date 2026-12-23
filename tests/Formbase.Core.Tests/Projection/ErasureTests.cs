using Formbase.Core.InMemory;
using Formbase.Core.Ports;
using Formbase.Core.Primitives;
using Formbase.Core.Projection;
using Formbase.Core.Query;
using Formbase.Core.Schema;

namespace Formbase.Core.Tests.Projection;

/// <summary>
/// Erasing content through the engine: gone from the raw store, then from every table it was projected into, without a
/// rebuild — and said to be gone only where it was seen to be.
/// </summary>
public sealed class ErasureTests
{
    private static readonly FormTypeRef Order = FormTypeRef.Create("order");
    private static readonly FormTypeRef Line = FormTypeRef.Create("order-line");
    private static readonly RecordKey Key = RecordKey.Create("O-1");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Rig
    {
        public Rig(Func<IProjectionStore, IProjectionStore>? store = null)
        {
            Hints.Declare(new FormTypeHints(Line, "order_lines", [new FieldHint("order_no", ColumnType.Text), new FieldHint("item", ColumnType.Text)]));
            Declare("orders");
            Store = store?.Invoke(Tables) ?? Tables;
            var proposer = new HintSchemaProposer(Hints);
            Projector = new Projector(Raw, proposer, Store, State, Hints);
            Engine = new FormbaseEngine(new IntakeService(Raw, Hints), Raw, Projector, new RecordQuery(Raw, proposer, Store, State), State, proposer);
        }

        public InMemoryRawStore Raw { get; } = new();

        public InMemoryFieldHintSource Hints { get; } = new();

        public InMemoryProjectionStore Tables { get; } = new();

        public InMemoryProjectionState State { get; } = new();

        public IProjectionStore Store { get; }

        public Projector Projector { get; }

        public FormbaseEngine Engine { get; }

        public void Declare(string table) => Hints.Declare(new FormTypeHints(Order, table,
            [new FieldHint("order_no", ColumnType.Text), new FieldHint("qty", ColumnType.Integer, Nullable: true)],
            [new RelationHint("lines", RelationKind.Child, Line, "order_no", "lines")]));

        public Task<DocumentId> SendAsync(string no, RecordKey? key = null, string qty = "1") => Engine.AcceptAsync(
            Order, DocumentBody.Parse($$"""{"order_no":"{{no}}","qty":{{qty}},"lines":[{"item":"bolt of {{no}}"},{"item":"nut of {{no}}"}]}"""), recordKey: key, cancellationToken: Ct);

        public async Task ProjectAsync()
        {
            await Engine.ProjectAsync(Order, Ct);
            await Engine.ProjectAsync(Line, Ct);
        }

        public async Task<IReadOnlyList<object?>> ValuesAsync(string table, string column) =>
            [.. (await Tables.QueryAsync(table, new QuerySpec(Limit: 100), Ct)).Select(r => r[column])];
    }

    [Fact]
    public async Task Erasing_a_record_clears_its_row_and_its_sections_rows_and_leaves_the_projection_current()
    {
        var rig = new Rig();
        await rig.SendAsync("one", Key);
        await rig.SendAsync("two", Key);
        await rig.SendAsync("other");
        await rig.ProjectAsync();

        var result = await rig.Engine.EraseAsync(Order, ErasureTarget.Of(Key), "asked to", Ct);

        result.ProjectionCleared.Should().BeTrue();
        result.UnclearedTables.Should().BeEmpty();
        result.Documents.Should().HaveCount(2);
        (await rig.ValuesAsync("orders", "order_no")).Should().Equal("other");
        (await rig.ValuesAsync("order_lines", "item")).Should().BeEquivalentTo(["bolt of other", "nut of other"]);
        (await rig.Engine.GetProjectionStatusAsync(Order, Ct)).State.Should().Be(ProjectionState.Projected, "nothing was appended and no rebuild is owed");
    }

    /// <summary>What came before the erased version was replaced by it; it does not stand again because its successor lost its content.</summary>
    [Fact]
    public async Task An_earlier_version_does_not_come_back_when_the_latest_is_erased()
    {
        var rig = new Rig();
        await rig.SendAsync("one", Key);
        var latest = await rig.SendAsync("two", Key);
        await rig.ProjectAsync();

        await rig.Engine.EraseAsync(Order, ErasureTarget.Of(latest), "asked to", Ct);

        (await rig.ValuesAsync("orders", "order_no")).Should().BeEmpty();
        rig.Declare("orders_again");
        await rig.ProjectAsync();
        (await rig.ValuesAsync("orders_again", "order_no")).Should().BeEmpty("a rebuild reads the same stream");
        await rig.SendAsync("three", Key);
        await rig.ProjectAsync();
        (await rig.ValuesAsync("orders_again", "order_no")).Should().Equal(["three"], "a document sent under the key later is a record again");
    }

    [Fact]
    public async Task Erasing_a_superseded_version_leaves_the_record_as_it_stands()
    {
        var rig = new Rig();
        var first = await rig.SendAsync("one", Key);
        await rig.SendAsync("two", Key);
        await rig.ProjectAsync();

        (await rig.Engine.EraseAsync(Order, ErasureTarget.Of(first), "asked to", Ct)).ProjectionCleared.Should().BeTrue();

        (await rig.ValuesAsync("orders", "order_no")).Should().Equal("two");
    }

    /// <summary>A redeclaration that moves the table leaves the old one where it was, rows and all.</summary>
    [Fact]
    public async Task A_table_an_earlier_declaration_named_is_cleared_too()
    {
        var rig = new Rig();
        await rig.SendAsync("one", Key);
        await rig.ProjectAsync();
        rig.Declare("orders_moved");
        await rig.ProjectAsync();
        (await rig.ValuesAsync("orders", "order_no")).Should().Equal("one");

        await rig.Engine.EraseAsync(Order, ErasureTarget.Of(Key), "asked to", Ct);

        (await rig.ValuesAsync("orders", "order_no")).Should().BeEmpty();
        (await rig.ValuesAsync("orders_moved", "order_no")).Should().BeEmpty();
    }

    [Fact]
    public async Task What_the_last_run_recorded_of_the_document_goes_with_it()
    {
        var rig = new Rig();
        await rig.SendAsync("one", Key, qty: "\"many\"");
        await rig.ProjectAsync();
        (await rig.Engine.GetProjectionFieldSkipsAsync(Order, Ct)).Should().ContainSingle();

        await rig.Engine.EraseAsync(Order, ErasureTarget.Of(Key), "asked to", Ct);

        (await rig.Engine.GetProjectionFieldSkipsAsync(Order, Ct)).Should().BeEmpty();
    }

    /// <summary>A store that does not answer must not hide that the raw content is gone, nor let the table pass for cleared; the same request later finishes it.</summary>
    [Fact]
    public async Task A_table_that_does_not_answer_is_said_and_a_repeat_clears_it()
    {
        FailingStore? failing = null;
        var rig = new Rig(inner => failing = new FailingStore(inner));
        await rig.SendAsync("one", Key);
        await rig.ProjectAsync();
        failing!.Down = "orders";

        var first = await rig.Engine.EraseAsync(Order, ErasureTarget.Of(Key), "asked to", Ct);

        first.ProjectionCleared.Should().BeFalse();
        first.UnclearedTables.Should().Equal("orders");
        first.Documents.Should().OnlyContain(d => d.Body == null);
        (await rig.ValuesAsync("orders", "order_no")).Should().Equal("one");
        (await rig.ValuesAsync("order_lines", "item")).Should().BeEmpty("one table down keeps no other from being cleared");

        failing.Down = null;
        var second = await rig.Engine.EraseAsync(Order, ErasureTarget.Of(Key), "again", Ct);

        second.ProjectionCleared.Should().BeTrue();
        second.Documents.Single().Erasure!.Reason.Should().Be("asked to");
        (await rig.ValuesAsync("orders", "order_no")).Should().BeEmpty();
    }

    /// <summary>Another process is changing the table: it may have read the content before it was erased.</summary>
    [Fact]
    public async Task A_table_another_run_is_changing_is_not_called_cleared()
    {
        var rig = new Rig();
        await rig.SendAsync("one", Key);
        await rig.ProjectAsync();
        await rig.State.BeginChangeAsync(Order, Ct);

        var result = await rig.Engine.EraseAsync(Order, ErasureTarget.Of(Key), "asked to", Ct);

        result.ProjectionCleared.Should().BeFalse();
        result.UnclearedTables.Should().Equal("orders");
        (await rig.State.ChangePendingAsync(Order, Ct)).Should().BeTrue("the other run's word is its own to take back");
    }

    [Theory]
    [InlineData("")]
    [InlineData("two\nlines")]
    public async Task A_reason_that_cannot_be_kept_erases_nothing(string reason)
    {
        var rig = new Rig();
        var id = await rig.SendAsync("one");

        await FluentActions.Awaiting(() => rig.Engine.EraseAsync(Order, ErasureTarget.Of(id), reason, Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => rig.Engine.EraseAsync(Order, ErasureTarget.Of(id), new string('a', 201), Ct)).Should().ThrowAsync<ArgumentException>();

        (await rig.Raw.GetAsync(id, Ct))!.Body.Should().NotBeNull();
        DocumentErasure.IsReason("half " + (char)0xD83D).Should().BeFalse("no store holds half of a character");
        DocumentErasure.IsReason("요청에 따라 지움 😀").Should().BeTrue();
    }

    private sealed class FailingStore(IProjectionStore inner) : IProjectionStore
    {
        public string? Down { get; set; }

        public Task<bool> TableExistsAsync(string tableName, CancellationToken cancellationToken = default) => inner.TableExistsAsync(tableName, cancellationToken);

        public Task DropTableAsync(string tableName, CancellationToken cancellationToken = default) => inner.DropTableAsync(tableName, cancellationToken);

        public Task CreateTableAsync(TableSchema schema, CancellationToken cancellationToken = default) => inner.CreateTableAsync(schema, cancellationToken);

        public Task ShapeTableAsync(TableSchema schema, CancellationToken cancellationToken = default) => inner.ShapeTableAsync(schema, cancellationToken);

        public Task<int> BulkInsertAsync(string tableName, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken = default) =>
            inner.BulkInsertAsync(tableName, rows, cancellationToken);

        public Task<int> ReplaceRowsAsync(
            string tableName, IReadOnlyCollection<RecordKey> removeKeys, IReadOnlyCollection<DocumentId> removeDocuments,
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken = default) =>
            tableName == Down ? throw new InvalidOperationException("The store does not answer.") : inner.ReplaceRowsAsync(tableName, removeKeys, removeDocuments, rows, cancellationToken);

        public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryAsync(string tableName, QuerySpec spec, CancellationToken cancellationToken = default) =>
            inner.QueryAsync(tableName, spec, cancellationToken);

        public Task<IReadOnlyList<AggregateGroup>> AggregateAsync(string tableName, AggregateSpec spec, CancellationToken cancellationToken = default) =>
            inner.AggregateAsync(tableName, spec, cancellationToken);
    }
}
