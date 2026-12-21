using Formbase.Core.InMemory;
using Formbase.Core.Ports;
using Formbase.Core.Primitives;
using Formbase.Core.Projection;
using Formbase.Core.Query;
using Formbase.Core.Schema;

namespace Formbase.Core.Tests.Projection;

/// <summary>
/// The four measured vocabulary axes (design 2026-07-23, adopted §3.12-①): identity-vs-display
/// (SourceKey/Name), time binding, relations, and the declaration version — each must survive
/// declaration → proposal → projection → fingerprint, with stage-1 semantics of preserve,
/// fingerprint, deliver.
/// </summary>
public class DeclarationVocabularyTests
{
    private static readonly FormTypeRef Qc = FormTypeRef.Create("qc");
    private static readonly FormTypeRef Defects = FormTypeRef.Create("defects");

    private sealed class Harness
    {
        public InMemoryRawStore Raw { get; } = new();
        public InMemoryFieldHintSource Hints { get; } = new();
        public RecordingProjectionStore Store { get; } = new();
        public InMemoryProjectionState State { get; } = new();
        public IntakeService Intake { get; }
        public Projector Projector { get; }

        public Harness()
        {
            Intake = new IntakeService(Raw, Hints);
            Projector = new Projector(Raw, new HintSchemaProposer(Hints), Store, State);
        }
    }

    [Fact]
    public async Task A_field_extracts_from_its_source_key_but_lands_under_its_name()
    {
        var h = new Harness();
        h.Hints.Declare(new FormTypeHints(Qc, "qc",
        [
            new FieldHint("lot_label", ColumnType.Text, Nullable: false, SourceKey: "lot"),
        ]));
        await h.Intake.AcceptAsync(Qc, DocumentBody.Parse("""{"lot":"L-1"}"""), cancellationToken: TestContext.Current.CancellationToken);

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Inserted.Should().Be(1);
        var rows = await h.Store.QueryAsync("qc", QuerySpec.All, TestContext.Current.CancellationToken);
        rows[0]["lot_label"].Should().Be("L-1", "the raw key and the projected column are two names, not one");
    }

    [Fact]
    public async Task Renaming_a_field_carries_its_data_through_reprojection()
    {
        var h = new Harness();
        h.Hints.Declare(new FormTypeHints(Qc, "qc",
        [
            new FieldHint("lot", ColumnType.Text, Nullable: false),
        ]));
        await h.Intake.AcceptAsync(Qc, DocumentBody.Parse("""{"lot":"L-1"}"""), cancellationToken: TestContext.Current.CancellationToken);
        await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        // The rename: display name changes, identity (extraction key) stays.
        h.Hints.Declare(new FormTypeHints(Qc, "qc",
        [
            new FieldHint("lot_number", ColumnType.Text, Nullable: false, SourceKey: "lot"),
        ]));
        var second = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        second.Inserted.Should().Be(1, "a renamed field must keep its data — the VibeBase field.rename scenario");
        var rows = await h.Store.QueryAsync("qc", QuerySpec.All, TestContext.Current.CancellationToken);
        rows[0]["lot_number"].Should().Be("L-1");
    }

    [Fact]
    public void Every_new_axis_reaches_the_fingerprint()
    {
        var baseline = new TableSchema("qc", [new ColumnDef("lot", ColumnType.Text)]);
        var sourceKey = new TableSchema("qc", [new ColumnDef("lot", ColumnType.Text, SourceKey: "lot_no")]);
        var binding = new TableSchema("qc",
            [new ColumnDef("lot", ColumnType.Text, Binding: FieldBinding.Snapshot, BindingTarget: "items.key")]);
        var relations = new TableSchema("qc", [new ColumnDef("lot", ColumnType.Text)],
            Relations: [new RelationDef("defects", RelationKind.Child, "defects", "qc_id")]);
        var version = new TableSchema("qc", [new ColumnDef("lot", ColumnType.Text)], DeclarationVersion: 2);

        var prints = new[] { baseline, sourceKey, binding, relations, version }
            .Select(s => s.Fingerprint()).ToArray();

        prints.Should().OnlyHaveUniqueItems(
            "a change on any axis must read as a different shape, or redeclaration staleness cannot see it");
    }

    /// <summary>
    /// A business name is how a person reads the field, not a shape: naming a field «로트 번호» after the
    /// fact must not read as a different table, or relabelling would rebuild every projection.
    /// </summary>
    [Fact]
    public async Task A_business_name_does_not_change_the_projected_shape()
    {
        var hints = new InMemoryFieldHintSource();
        var proposer = new HintSchemaProposer(hints);
        hints.Declare(new FormTypeHints(Qc, "qc", [new FieldHint("lot", ColumnType.Text)]));
        var unnamed = await proposer.ProposeAsync(Qc, TestContext.Current.CancellationToken);

        hints.Declare(new FormTypeHints(Qc, "qc", [new FieldHint("lot", ColumnType.Text, BusinessName: "로트 번호")]));
        var named = await proposer.ProposeAsync(Qc, TestContext.Current.CancellationToken);

        named!.Fingerprint().Should().Be(unnamed!.Fingerprint());
    }

    [Fact]
    public async Task A_form_business_name_does_not_change_the_projected_shape()
    {
        var hints = new InMemoryFieldHintSource();
        var proposer = new HintSchemaProposer(hints);
        hints.Declare(new FormTypeHints(Qc, "qc", [new FieldHint("lot", ColumnType.Text)]));
        var unnamed = await proposer.ProposeAsync(Qc, TestContext.Current.CancellationToken);

        hints.Declare(new FormTypeHints(Qc, "qc", [new FieldHint("lot", ColumnType.Text)], BusinessName: "품질 검사표"));
        var named = await proposer.ProposeAsync(Qc, TestContext.Current.CancellationToken);

        named!.Fingerprint().Should().Be(unnamed!.Fingerprint());
    }

    [Fact]
    public void A_blank_form_business_name_is_refused_however_it_is_given()
    {
        var construct = () => new FormTypeHints(Qc, "qc", [], BusinessName: " ");
        var with = () => new FormTypeHints(Qc, "qc", []) with { BusinessName = "" };

        construct.Should().Throw<ArgumentException>().WithMessage("*business name*");
        with.Should().Throw<ArgumentException>().WithMessage("*business name*");
    }

    [Fact]
    public void A_blank_business_name_is_refused_however_it_is_given()
    {
        var construct = () => new FieldHint("lot", ColumnType.Text, BusinessName: " ");
        var with = () => new FieldHint("lot", ColumnType.Text) with { BusinessName = "" };

        construct.Should().Throw<ArgumentException>().WithMessage("*business name*");
        with.Should().Throw<ArgumentException>().WithMessage("*business name*");
    }

    [Fact]
    public async Task Declared_relations_reach_the_projection_store_with_resolved_target_tables()
    {
        var h = new Harness();
        h.Hints.Declare(new FormTypeHints(Defects, "qc_defects",
        [
            new FieldHint("code", ColumnType.Text),
        ]));
        h.Hints.Declare(new FormTypeHints(Qc, "qc",
            [new FieldHint("lot", ColumnType.Text, Nullable: false)],
            Relations: [new RelationHint("defects", RelationKind.Child, Defects, "qc_id")]));
        await h.Intake.AcceptAsync(Qc, DocumentBody.Parse("""{"lot":"L-1"}"""), cancellationToken: TestContext.Current.CancellationToken);

        await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        var created = h.Store.CreatedSchemas.Last(s => s.TableName == "qc");
        created.Relations.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new RelationDef("defects", RelationKind.Child, "qc_defects", "qc_id", Defects),
            "the declared relation must arrive at the adapter seam with the target's declared table name and form type");
    }

    [Fact]
    public async Task A_snapshot_binding_survives_into_the_created_schema()
    {
        var h = new Harness();
        h.Hints.Declare(new FormTypeHints(FormTypeRef.Create("items"), "master_items",
        [
            new FieldHint("key", ColumnType.Text),
            new FieldHint("price", ColumnType.Decimal),
        ]));
        h.Hints.Declare(new FormTypeHints(Qc, "qc",
        [
            new FieldHint("lot", ColumnType.Text, Nullable: false),
            new FieldHint("unit_price", ColumnType.Decimal,
                Binding: FieldBinding.Snapshot,
                Target: new EntityRef(FormTypeRef.Create("items"), "price")),
        ]));
        await h.Intake.AcceptAsync(Qc, DocumentBody.Parse("""{"lot":"L-1","unit_price":12.5}"""), cancellationToken: TestContext.Current.CancellationToken);

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        // Stage-1 semantics: the value still comes from raw (fixed-then is what raw already is);
        // what must not drop is the declared meaning.
        result.Inserted.Should().Be(1);
        var created = h.Store.CreatedSchemas.Last(s => s.TableName == "qc");
        var column = created.Columns.Single(c => c.Name == "unit_price");
        column.Binding.Should().Be(FieldBinding.Snapshot);
        column.BindingTarget.Should().Be("master_items.price");
    }

    [Fact]
    public async Task A_reference_binding_does_not_project_the_documents_own_copy()
    {
        var h = new Harness();
        h.Hints.Declare(new FormTypeHints(FormTypeRef.Create("items"), "master_items",
        [
            new FieldHint("key", ColumnType.Text),
            new FieldHint("price", ColumnType.Decimal),
        ]));
        h.Hints.Declare(new FormTypeHints(Qc, "qc",
        [
            new FieldHint("lot", ColumnType.Text, Nullable: false),
            new FieldHint("unit_price", ColumnType.Decimal,
                Binding: FieldBinding.Reference,
                Target: new EntityRef(FormTypeRef.Create("items"), "price", TargetLookup.Field("key"), "lot")),
        ]));
        // The document carries a copy of the referenced value — forms routinely do.
        await h.Intake.AcceptAsync(Qc, DocumentBody.Parse("""{"lot":"L-1","unit_price":12.5}"""), cancellationToken: TestContext.Current.CancellationToken);

        await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        var rows = await h.Store.QueryAsync("qc", QuerySpec.All, TestContext.Current.CancellationToken);
        rows[0]["unit_price"].Should().BeNull(
            "a true-now declaration must not be answered with the document's fixed-then copy — "
            + "an empty box can still be filled, a wrong value is never found");
    }

    [Fact]
    public async Task An_unresolved_reference_is_reported_on_the_projection_result()
    {
        var h = new Harness();
        h.Hints.Declare(new FormTypeHints(Qc, "qc",
        [
            new FieldHint("lot", ColumnType.Text, Nullable: false),
            // No lookup: nothing can find the item, so nothing can compute the value.
            new FieldHint("unit_price", ColumnType.Decimal,
                Binding: FieldBinding.Reference,
                Target: new EntityRef(FormTypeRef.Create("items"), "price")),
        ]));
        await h.Intake.AcceptAsync(Qc, DocumentBody.Parse("""{"lot":"L-1","unit_price":12.5}"""), cancellationToken: TestContext.Current.CancellationToken);

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.UnresolvedReferences.Should().Equal(["unit_price"],
            "leaving the box empty without saying so is the same silence in a quieter form");
    }

    [Fact]
    public async Task An_unresolved_reference_column_is_created_nullable_even_when_declared_required()
    {
        var h = new Harness();
        h.Hints.Declare(new FormTypeHints(Qc, "qc",
        [
            new FieldHint("lot", ColumnType.Text, Nullable: false),
            new FieldHint("unit_price", ColumnType.Decimal, Nullable: false,
                Binding: FieldBinding.Reference,
                Target: new EntityRef(FormTypeRef.Create("items"), "price", TargetLookup.Field("key"), "lot")),
        ]));
        await h.Intake.AcceptAsync(Qc, DocumentBody.Parse("""{"lot":"L-1","unit_price":12.5}"""), cancellationToken: TestContext.Current.CancellationToken);

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        var created = h.Store.CreatedSchemas.Last(s => s.TableName == "qc");
        created.Columns.Single(c => c.Name == "unit_price").Nullable.Should().BeTrue(
            "projection leaves a reference empty — the store computes it when read — so declaring the column "
            + "NOT NULL would make the store reject every row the engine itself emptied");
        result.Inserted.Should().Be(1, "the document is fine — the reference is the store's to compute");
    }

    [Fact]
    public async Task A_stored_field_is_never_reported_as_an_unresolved_reference()
    {
        var h = new Harness();
        h.Hints.Declare(new FormTypeHints(Qc, "qc",
        [
            new FieldHint("lot", ColumnType.Text, Nullable: false),
        ]));
        await h.Intake.AcceptAsync(Qc, DocumentBody.Parse("""{"lot":"L-1"}"""), cancellationToken: TestContext.Current.CancellationToken);

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Inserted.Should().Be(1);
        result.UnresolvedReferences.Should().BeEmpty("only a Reference binding is unresolved");
    }

    [Fact]
    public async Task An_undeclared_relation_target_falls_back_to_its_type_name()
    {
        var h = new Harness();
        h.Hints.Declare(new FormTypeHints(Qc, "qc",
            [new FieldHint("lot", ColumnType.Text, Nullable: false)],
            Relations: [new RelationHint("defects", RelationKind.Reference, Defects, "defect_id")]));
        await h.Intake.AcceptAsync(Qc, DocumentBody.Parse("""{"lot":"L-1"}"""), cancellationToken: TestContext.Current.CancellationToken);

        await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        h.Store.CreatedSchemas.Last(s => s.TableName == "qc")
            .Relations.Should().ContainSingle().Which.TargetTable.Should().Be("defects",
                "an undeclared target keeps the declaration deliverable — its form-type name is the table-name convention");
    }

    /// <summary>Wraps the in-memory store to expose the schemas CreateTableAsync received.</summary>
    private sealed class RecordingProjectionStore : IProjectionStore
    {
        private readonly InMemoryProjectionStore _inner = new();

        public List<TableSchema> CreatedSchemas { get; } = [];

        public Task<bool> TableExistsAsync(string tableName, CancellationToken cancellationToken = default)
            => _inner.TableExistsAsync(tableName, cancellationToken);
        public Task DropTableAsync(string tableName, CancellationToken cancellationToken = default)
            => _inner.DropTableAsync(tableName, cancellationToken);
        public Task CreateTableAsync(TableSchema schema, CancellationToken cancellationToken = default)
        {
            CreatedSchemas.Add(schema);
            return _inner.CreateTableAsync(schema, cancellationToken);
        }

        public Task ShapeTableAsync(TableSchema schema, CancellationToken cancellationToken = default)
        {
            CreatedSchemas.Add(schema);
            return _inner.ShapeTableAsync(schema, cancellationToken);
        }

        public Task<int> BulkInsertAsync(string tableName, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken = default)
            => _inner.BulkInsertAsync(tableName, rows, cancellationToken);
        public Task<int> ReplaceRowsAsync(string tableName, IReadOnlyCollection<RecordKey> removeKeys, IReadOnlyCollection<DocumentId> removeDocuments, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken = default)
            => _inner.ReplaceRowsAsync(tableName, removeKeys, removeDocuments, rows, cancellationToken);
        public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryAsync(string tableName, QuerySpec spec, CancellationToken cancellationToken = default)
            => _inner.QueryAsync(tableName, spec, cancellationToken);

        public Task<IReadOnlyList<AggregateGroup>> AggregateAsync(string tableName, AggregateSpec spec, CancellationToken cancellationToken = default)
            => _inner.AggregateAsync(tableName, spec, cancellationToken);
    }
}
