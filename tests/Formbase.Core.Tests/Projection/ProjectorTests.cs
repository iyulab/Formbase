using Formbase.Core.InMemory;
using Formbase.Core.Ports;
using Formbase.Core.Primitives;
using Formbase.Core.Projection;
using Formbase.Core.Query;
using Formbase.Core.Schema;

namespace Formbase.Core.Tests.Projection;

public class ProjectorTests
{
    private static readonly FormTypeRef Qc = FormTypeRef.Create("qc");
    private const string Table = "qc";

    private sealed class Harness
    {
        public InMemoryRawStore Raw { get; } = new();
        public InMemoryFieldHintSource Hints { get; } = new();
        public InMemoryProjectionStore Store { get; } = new();
        public InMemoryProjectionState State { get; } = new();
        public IntakeService Intake { get; }
        public Projector Projector { get; }

        public Harness()
        {
            Intake = new IntakeService(Raw, Hints);
            Projector = new Projector(Raw, new HintSchemaProposer(Hints), Store, State);
        }

        public void DeclareQcHints() => Hints.Declare(new FormTypeHints(Qc, Table,
        [
            new FieldHint("lot", ColumnType.Text, Nullable: false),
            new FieldHint("qty", ColumnType.Integer, Nullable: true),
        ]));

        public Task Accept(string json) => Intake.AcceptAsync(Qc, DocumentBody.Parse(json));
    }

    [Fact]
    public async Task Projecting_without_hints_is_a_no_op()
    {
        var h = new Harness();
        await h.Accept("""{"lot":"L-1","qty":1}""");

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Projected.Should().BeFalse();
        (await h.State.GetAsync(Qc, TestContext.Current.CancellationToken)).Should().BeNull();
        (await h.Store.TableExistsAsync(Table, TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Fact]
    public async Task Projecting_with_hints_builds_the_table_and_records_the_watermark()
    {
        var h = new Harness();
        h.DeclareQcHints();
        await h.Accept("""{"lot":"L-1","qty":10}""");
        await h.Accept("""{"lot":"L-2","qty":20}""");

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Projected.Should().BeTrue();
        result.Inserted.Should().Be(2);
        result.Skipped.Should().BeEmpty();
        (await h.State.GetAsync(Qc, TestContext.Current.CancellationToken))?.Watermark.Should().Be(new Watermark(2));

        var rows = await h.Store.QueryAsync(Table, QuerySpec.All, TestContext.Current.CancellationToken);
        rows.Should().HaveCount(2);
        rows[0].Should().ContainKeys(ProjectionSystemColumns.DocumentId, ProjectionSystemColumns.Watermark, "lot", "qty");
        rows[0]["lot"].Should().Be("L-1");
        rows[0]["qty"].Should().Be(10L);
    }

    [Fact]
    public async Task A_missing_required_field_skips_only_that_document()
    {
        var h = new Harness();
        h.DeclareQcHints();
        await h.Accept("""{"lot":"L-1","qty":10}""");
        await h.Accept("""{"qty":20}""");           // 'lot' is required and absent
        await h.Accept("""{"lot":"L-3"}""");        // 'qty' is nullable and absent — OK

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Inserted.Should().Be(2);
        result.Skipped.Should().ContainSingle().Which.Reason.Should().Contain("lot");

        var rows = await h.Store.QueryAsync(Table, QuerySpec.All, TestContext.Current.CancellationToken);
        rows.Should().HaveCount(2);
        rows.Should().Contain(r => Equals(r["lot"], "L-3") && r["qty"] == null);
    }

    [Fact]
    public async Task Absent_fields_are_counted_apart_from_explicit_nulls()
    {
        var h = new Harness();
        h.DeclareQcHints();
        await h.Accept("""{"lot":"L-1","qty":null}"""); // explicit null — the writer said "no value"
        await h.Accept("""{"lot":"L-2"}""");            // absent — the field did not exist for this document
        await h.Accept("""{"lot":"L-3","qty":3}""");

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Inserted.Should().Be(3);
        result.AbsentFieldCounts.Should().Equal(new Dictionary<string, int> { ["qty"] = 1 },
            "an explicit null is an answer; a field the document never had is a different fact");
    }

    // --- a field a document's own declaration did not yet have is not a field the document left out ---

    private static FormTypeHints QcHints(params FieldHint[] fields) => new(Qc, Table, fields);

    private static readonly FieldHint Lot = new("lot", ColumnType.Text, Nullable: false);
    private static readonly FieldHint Qty = new("qty", ColumnType.Integer, Nullable: true);

    private static Projector ProjectorReadingDeclarations(Harness h) =>
        new(h.Raw, new HintSchemaProposer(h.Hints), h.Store, h.State, h.Hints);

    [Fact]
    public async Task A_field_added_after_a_document_is_not_counted_as_absent_from_it()
    {
        var h = new Harness();
        h.Hints.Declare(QcHints(Lot));
        await h.Accept("""{"lot":"L-1"}""");
        await h.Accept("""{"lot":"L-2"}""");
        h.Hints.Declare(QcHints(Lot, Qty));
        await h.Accept("""{"lot":"L-3"}""");           // declared qty, did not send it
        await h.Accept("""{"lot":"L-4","qty":4}""");

        var result = await ProjectorReadingDeclarations(h).ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Inserted.Should().Be(4);
        result.AbsentFieldCounts.Should().Equal(new Dictionary<string, int> { ["qty"] = 1 }, "only the document written under a declaration that had qty left it out");
        result.NotYetDeclaredFieldCounts.Should().Equal(new Dictionary<string, int> { ["qty"] = 2 }, "the first two documents were accepted before qty was declared");
    }

    /// <summary>Intake is raw-first: a document taken before any declaration had no fields to leave out.</summary>
    [Fact]
    public async Task A_document_accepted_before_any_declaration_is_not_absent_any_field()
    {
        var h = new Harness();
        await h.Accept("""{"lot":"L-1"}""");
        h.Hints.Declare(QcHints(Lot, Qty));
        await h.Accept("""{"lot":"L-2"}""");

        var result = await ProjectorReadingDeclarations(h).ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.AbsentFieldCounts.Should().Equal(new Dictionary<string, int> { ["qty"] = 1 });
        result.NotYetDeclaredFieldCounts.Should().Equal(new Dictionary<string, int> { ["qty"] = 1 });
    }

    /// <summary>The same label written twice is two declarations; the sequence is what a document names.</summary>
    [Fact]
    public async Task A_document_is_held_to_the_declaration_it_names_even_when_a_label_is_reused()
    {
        var h = new Harness();
        h.Hints.Declare(QcHints(Lot, Qty) with { DeclarationVersion = 1 });
        await h.Accept("""{"lot":"L-1"}""");
        h.Hints.Declare(QcHints(Lot, Qty, new FieldHint("note", ColumnType.Text)) with { DeclarationVersion = 1 });
        await h.Accept("""{"lot":"L-2","qty":2}""");

        var result = await ProjectorReadingDeclarations(h).ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.AbsentFieldCounts.Should().Equal(new Dictionary<string, int> { ["qty"] = 1, ["note"] = 1 });
        result.NotYetDeclaredFieldCounts.Should().Equal(new Dictionary<string, int> { ["note"] = 1 });
    }

    /// <summary>No history to read, or a document that names no declaration: the absence is counted as it always was.</summary>
    [Fact]
    public async Task Without_a_declaration_history_every_absence_is_an_absence()
    {
        var h = new Harness();
        h.Hints.Declare(QcHints(Lot));
        await h.Accept("""{"lot":"L-1"}""");
        h.Hints.Declare(QcHints(Lot, Qty));
        await h.Accept("""{"lot":"L-2"}""");

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.AbsentFieldCounts.Should().Equal(new Dictionary<string, int> { ["qty"] = 2 });
        result.NotYetDeclaredFieldCounts.Should().BeEmpty();
    }

    /// <summary>A <c>0</c> is stamped by intake, but a projector with no history to read tells nothing and counts the absence.</summary>
    [Fact]
    public async Task A_projector_with_no_declaration_source_counts_every_absence_even_for_documents_stamped_zero()
    {
        var h = new Harness();
        await h.Accept("""{"lot":"L-1"}""");
        h.Hints.Declare(QcHints(Lot, Qty));

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.AbsentFieldCounts.Should().Equal(new Dictionary<string, int> { ["qty"] = 1 });
        result.NotYetDeclaredFieldCounts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_document_that_names_no_declaration_keeps_its_absences()
    {
        var h = new Harness();
        h.Hints.Declare(QcHints(Lot, Qty));
        await h.Raw.AppendAsync(Qc, DocumentId.New(), DocumentBody.Parse("""{"lot":"L-1"}"""), cancellationToken: TestContext.Current.CancellationToken);

        var result = await ProjectorReadingDeclarations(h).ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.AbsentFieldCounts.Should().Equal(new Dictionary<string, int> { ["qty"] = 1 });
        result.NotYetDeclaredFieldCounts.Should().BeEmpty();
    }

    /// <summary>A run that brings the table forward classifies the documents it reads the same way a rebuild would.</summary>
    [Fact]
    public async Task A_run_bringing_the_table_forward_classifies_the_new_documents()
    {
        var h = new Harness();
        h.Hints.Declare(QcHints(Lot, Qty));
        await h.Accept("""{"lot":"L-1","qty":1}""");
        var projector = ProjectorReadingDeclarations(h);
        await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);
        await h.Accept("""{"lot":"L-2"}""");

        var result = await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Mode.Should().Be(ProjectionMode.Incremental);
        result.AbsentFieldCounts.Should().Equal(new Dictionary<string, int> { ["qty"] = 1 });
        result.NotYetDeclaredFieldCounts.Should().BeEmpty();
    }

    // --- what the documents carry and no column reads ---

    [Fact]
    public async Task A_field_the_documents_carry_and_no_column_reads_is_named_with_how_many_carry_it()
    {
        var h = new Harness();
        h.DeclareQcHints();
        await h.Accept("""{"lot":"L-1","qty":1}""");
        await h.Accept("""{"lot":"L-2","quantity":2}""");                 // renamed at the sender
        await h.Accept("""{"lot":"L-3","quantity":null,"note":"new"}""");  // an explicit null is carried
        await h.Accept("""{"quantity":4}""");                              // not projected: lot is required

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Inserted.Should().Be(3);
        result.AbsentFieldCounts.Should().Equal(new Dictionary<string, int> { ["qty"] = 2 });
        result.UndeclaredFields.Select(f => (f.SourceKey, f.Count)).Should().Equal(("quantity", 3), ("note", 1));
        result.UndeclaredFieldsTruncated.Should().BeFalse();
        var documents = await h.Raw.StreamAsync(Qc, Watermark.Zero, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);
        result.UndeclaredFields.Select(f => f.DocumentId).Should().Equal(documents[1].Id, documents[2].Id);
    }

    /// <summary>Its superseded versions are not the record's: only the document that stands for it is read, by a rebuild and by a run bringing the table forward.</summary>
    [Fact]
    public async Task A_run_bringing_the_table_forward_names_what_the_new_documents_carry()
    {
        var h = new Harness();
        h.DeclareQcHints();
        await h.Accept("""{"lot":"L-1","old":1}""");
        (await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken)).UndeclaredFields.Should().ContainSingle(f => f.SourceKey == "old");
        await h.Accept("""{"lot":"L-2","new":1}""");

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Mode.Should().Be(ProjectionMode.Incremental);
        result.UndeclaredFields.Should().ContainSingle().Which.SourceKey.Should().Be("new");
    }

    /// <summary>The name given is a source key: declared as one, it reads the field, and the field is no longer named.</summary>
    [Fact]
    public async Task What_is_named_can_be_declared_as_it_is_written()
    {
        var h = new Harness();
        FieldHint[] fields = [Lot, new FieldHint("city", ColumnType.Text, SourceKey: "/customer/city"), new FieldHint("tags", ColumnType.Jsonb), new FieldHint("first", ColumnType.Text, SourceKey: "/marks/0")];
        h.Hints.Declare(QcHints(fields));
        await h.Accept("""{"lot":"L-1","customer":{"city":"Busan","tel/no":"1"},"tags":{"a":1},"marks":["x","y"],"/odd":"z"}""");

        var before = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);
        before.UndeclaredFields.Select(f => f.SourceKey).Should().BeEquivalentTo("/customer/tel~1no", "/~1odd");

        h.Hints.Declare(QcHints([.. fields, .. before.UndeclaredFields.Select((f, i) => new FieldHint($"found{i}", ColumnType.Text, SourceKey: f.SourceKey))]));
        var after = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        after.UndeclaredFields.Should().BeEmpty();
        after.AbsentFieldCounts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_run_names_a_bounded_number_of_undeclared_fields_and_says_when_there_were_more()
    {
        var h = new Harness();
        h.DeclareQcHints();
        var members = string.Join(',', Enumerable.Range(0, 101).Select(n => $"\"k{n:000}\":{n}"));
        await h.Accept($"{{\"lot\":\"L-1\",{members}}}");
        await h.Accept("""{"lot":"L-2","k000":1,"k100":1}""");

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.UndeclaredFields.Should().HaveCount(100);
        result.UndeclaredFields[0].Should().Match<UndeclaredField>(f => f.SourceKey == "k000" && f.Count == 2);
        result.UndeclaredFieldsTruncated.Should().BeTrue();
    }

    [Theory]
    [InlineData("2026-01-15", "2026-01-15T00:00:00+00:00")]
    [InlineData("2026-01-15T09:30:00", "2026-01-15T09:30:00+00:00")]
    [InlineData("2026-01-15T09:30:00Z", "2026-01-15T09:30:00+00:00")]
    [InlineData("2026-01-15T09:30:00+09:00", "2026-01-15T00:30:00+00:00")]
    public async Task A_timestamp_without_an_offset_is_read_as_UTC_whatever_the_host_zone(string written, string expected)
    {
        var h = new Harness();
        h.Hints.Declare(new FormTypeHints(Qc, Table,
        [
            new FieldHint("lot", ColumnType.Text, Nullable: false),
            new FieldHint("at", ColumnType.Timestamp, Nullable: true),
        ]));
        await h.Accept($$"""{"lot":"L-1","at":"{{written}}"}""");

        await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        var rows = await h.Store.QueryAsync(Table, QuerySpec.All, TestContext.Current.CancellationToken);
        rows.Should().ContainSingle().Which["at"].Should().BeOfType<DateTimeOffset>()
            .Which.UtcDateTime.Should().Be(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture).UtcDateTime,
                "a calendar date is not an instant in the projecting machine's zone — the same document must project to the same value everywhere");
    }

    [Fact]
    public async Task Absence_counts_cover_only_rows_that_landed()
    {
        var h = new Harness();
        h.DeclareQcHints();
        await h.Accept("""{"qty":1}"""); // skipped — required 'lot' absent; its absences are reported via the skip, not the counts

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Skipped.Should().ContainSingle();
        result.AbsentFieldCounts.Should().BeEmpty();
    }

    /// <summary>
    /// JSON writes one number many ways (<c>100</c>, <c>1e2</c>, <c>100.0</c>), and a store that keeps the raw document may keep it
    /// as written or normalized (PostgreSQL's <c>jsonb</c> keeps <c>1e2</c> as <c>100</c>). An integer column takes the value, so the same
    /// document projects the same on every store; a number that is not whole, or does not fit, is still a skip.
    /// </summary>
    [Fact]
    public async Task An_integer_column_takes_a_json_number_whatever_its_spelling_when_the_value_is_whole()
    {
        var h = new Harness();
        h.DeclareQcHints();
        await h.Accept("""{"lot":"a","qty":100}""");
        await h.Accept("""{"lot":"b","qty":1e2}""");
        await h.Accept("""{"lot":"c","qty":100.0}""");
        await h.Accept("""{"lot":"d","qty":1.5}""");
        await h.Accept("""{"lot":"e","qty":9223372036854775808}""");

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        var rows = await h.Store.QueryAsync(Table, new QuerySpec(), TestContext.Current.CancellationToken);
        rows.Where(r => r["qty"] is not null).Select(r => (string)r["lot"]!).Order().Should().Equal("a", "b", "c");
        rows.Where(r => r["qty"] is not null).Select(r => Convert.ToInt64(r["qty"], System.Globalization.CultureInfo.InvariantCulture)).Should().OnlyContain(q => q == 100);
        result.SkippedFields.Should().HaveCount(2, "1.5 is not whole and 2^63 does not fit; each is a skipped field, not a rounded value");
    }

    [Fact]
    public async Task A_required_field_skip_names_absent_and_null_differently()
    {
        var h = new Harness();
        h.DeclareQcHints();
        await h.Accept("""{"qty":1}""");              // 'lot' absent
        await h.Accept("""{"lot":null,"qty":2}""");   // 'lot' explicitly null

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Skipped.Should().HaveCount(2);
        result.Skipped[0].Reason.Should().Contain("absent");
        result.Skipped[1].Reason.Should().Contain("null");
        result.Skipped.Select(s => (s.Kind, s.Field, s.Row)).Should().Equal(
            (ProjectionSkipKind.RequiredFieldAbsent, "lot", null), (ProjectionSkipKind.RequiredFieldNull, "lot", null));
    }

    [Fact]
    public async Task A_no_schema_result_reports_no_absences()
    {
        var h = new Harness();
        await h.Accept("""{"lot":"L-1"}""");

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Projected.Should().BeFalse();
        result.AbsentFieldCounts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_structured_value_in_a_text_column_is_a_skip_not_a_json_string()
    {
        // Text was the one target that filled a structural mismatch with a plausible value: an array
        // arriving for a text column landed as its JSON ('["L-1"]'), skip-free, where Integer or
        // Timestamp would have recorded a skip. Same input, same answer now -- and the reason points
        // at the declaration that keeps the structure.
        var h = new Harness();
        h.DeclareQcHints();
        await h.Accept("""{"lot":["L-1","L-2"],"qty":1}""");
        await h.Accept("""{"lot":{"id":"L-3"},"qty":2}""");
        await h.Accept("""{"lot":"L-4","qty":3}""");

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Inserted.Should().Be(1);
        result.Skipped.Should().HaveCount(2);
        result.Skipped.Should().AllSatisfy(s => s.Reason.Should().Contain("lot").And.Contain("Jsonb"));
        result.Skipped.Should().AllSatisfy(s => (s.Kind, s.Field).Should().Be((ProjectionSkipKind.ValueNotConvertible, "lot")));
        var rows = await h.Store.QueryAsync(Table, QuerySpec.All, TestContext.Current.CancellationToken);
        rows.Should().ContainSingle().Which["lot"].Should().Be("L-4");
    }

    [Fact]
    public async Task An_array_skip_names_both_ways_out_and_an_object_skip_only_Jsonb()
    {
        // An array in a text column may be one value (a list of codes) or rows of their own (a
        // repeated section). Pointing only at Jsonb steers the second kind the wrong way: into one
        // column holding every row. The other way out is a child relation naming the array as its
        // section field, which projects each item as a row of the child.
        var h = new Harness();
        h.DeclareQcHints();
        await h.Accept("""{"lot":[{"item":"pressure","value":12.3}],"qty":1}""");
        await h.Accept("""{"lot":{"id":"L-3"},"qty":2}""");

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Skipped.Should().HaveCount(2);
        result.Skipped[0].Reason.Should().Contain("Jsonb").And.Contain("section field of a child relation");
        result.Skipped[1].Reason.Should().Contain("Jsonb").And.NotContain("section");
    }

    [Fact]
    public async Task A_scalar_that_is_not_a_string_still_projects_into_a_text_column()
    {
        // The structural rule is about arrays and objects only. A number or a boolean has one text
        // form and keeps landing as it did.
        var h = new Harness();
        h.DeclareQcHints();
        await h.Accept("""{"lot":42,"qty":1}""");
        await h.Accept("""{"lot":true,"qty":2}""");

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Inserted.Should().Be(2);
        result.Skipped.Should().BeEmpty();
    }

    [Fact]
    public async Task A_type_mismatch_in_a_required_field_skips_the_document()
    {
        var h = new Harness();
        h.Hints.Declare(new FormTypeHints(Qc, Table,
        [
            new FieldHint("lot", ColumnType.Text, Nullable: false),
            new FieldHint("qty", ColumnType.Integer, Nullable: false),
        ]));
        await h.Accept("""{"lot":"L-1","qty":"not-a-number"}""");

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Inserted.Should().Be(0);
        result.Skipped.Should().ContainSingle().Which.Reason.Should().Contain("qty");
        result.SkippedFields.Should().BeEmpty("the document was dropped whole — there is no row whose field was emptied");
    }

    [Fact]
    public async Task A_type_mismatch_in_an_optional_field_empties_that_field_and_keeps_the_row()
    {
        var h = new Harness();
        h.DeclareQcHints();
        await h.Accept("""{"lot":"L-1","qty":"not-a-number"}""");

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Inserted.Should().Be(1, "the row stands without an optional field — hiding it would trade one empty box for a missing row");
        result.Skipped.Should().BeEmpty();
        var emptied = result.SkippedFields.Should().ContainSingle().Subject;
        emptied.Field.Should().Be("qty");
        emptied.Kind.Should().Be(ProjectionSkipKind.ValueNotConvertible);
        emptied.Row.Should().BeNull("the table is not a section's");
        emptied.Reason.Should().Contain("qty").And.Contain("Integer");
        result.AbsentFieldCounts.Should().BeEmpty("the document did carry a value — it was unconvertible, not absent");

        var rows = await h.Store.QueryAsync(Table, QuerySpec.All, TestContext.Current.CancellationToken);
        var row = rows.Should().ContainSingle().Subject;
        row["lot"].Should().Be("L-1");
        row["qty"].Should().BeNull();
        emptied.DocumentId.Value.Should().Be((Guid)row[ProjectionSystemColumns.DocumentId]!);
    }

    [Fact]
    public async Task The_emptied_fields_are_recorded_with_the_run_and_replaced_by_the_next()
    {
        var h = new Harness();
        h.DeclareQcHints();
        await h.Accept("""{"lot":"L-1","qty":[1,2]}""");

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        (await h.State.GetFieldSkipsAsync(Qc, TestContext.Current.CancellationToken))
            .Should().Equal(result.SkippedFields, "a reader who missed the run response gets the same answer");

        await h.Accept("""{"lot":"L-1","qty":2}"""); // a later document for a new record — the first still stands
        h.Hints.Declare(new FormTypeHints(Qc, Table, [new FieldHint("lot", ColumnType.Text, Nullable: false)]));
        await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        (await h.State.GetFieldSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().BeEmpty(
            "the new declaration no longer asks for the field, so nothing was emptied this time");
    }

    /// <summary>
    /// The shape a hand-edited file produces: one optional date column holding a written date, a dotted local
    /// date, free text, and nothing. Every document must land; only a written date is read, and the other two
    /// texts are emptied and reported rather than guessed at.
    /// </summary>
    [Fact]
    public async Task Hand_written_dates_land_as_rows_and_only_a_written_date_is_read()
    {
        var h = new Harness();
        h.Hints.Declare(new FormTypeHints(Qc, Table,
        [
            new FieldHint("lot", ColumnType.Text, Nullable: false),
            new FieldHint("received", ColumnType.Timestamp),
        ]));
        await h.Accept("""{"lot":"L-1","received":"2026-01-15"}""");
        await h.Accept("""{"lot":"L-2","received":"2026. 1. 16."}""");
        await h.Accept("""{"lot":"L-3","received":"last week"}""");
        await h.Accept("""{"lot":"L-4"}""");

        var result = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Inserted.Should().Be(4);
        result.Skipped.Should().BeEmpty();
        result.SkippedFields.Should().HaveCount(2).And.OnlyContain(skip => skip.Field == "received");
        result.AbsentFieldCounts.Should().Equal(new Dictionary<string, int> { ["received"] = 1 });

        var rows = (await h.Store.QueryAsync(Table, QuerySpec.All, TestContext.Current.CancellationToken))
            .ToDictionary(r => (string)r["lot"]!, r => (DateTimeOffset?)r["received"]);
        rows["L-1"].Should().Be(new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero));
        rows["L-2"].Should().BeNull();
        rows["L-3"].Should().BeNull();
        rows["L-4"].Should().BeNull();
    }

    [Fact]
    public async Task Re_projection_brings_the_table_forward_and_advances_the_watermark()
    {
        var h = new Harness();
        h.DeclareQcHints();
        await h.Accept("""{"lot":"L-1","qty":1}""");
        await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        await h.Accept("""{"lot":"L-2","qty":2}""");
        var second = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        second.Mode.Should().Be(ProjectionMode.Incremental, "nothing about the shape changed, so only what was appended is read");
        second.Inserted.Should().Be(1, "the run's counts cover the documents it read");
        (await h.State.GetAsync(Qc, TestContext.Current.CancellationToken))?.Watermark.Should().Be(new Watermark(2));
        (await h.Store.QueryAsync(Table, QuerySpec.All, TestContext.Current.CancellationToken)).Should().HaveCount(2);
    }

    [Fact]
    public async Task Re_projecting_unchanged_raw_does_not_duplicate_rows()
    {
        var h = new Harness();
        h.DeclareQcHints();
        await h.Accept("""{"lot":"L-1","qty":1}""");
        await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        (await h.Store.QueryAsync(Table, QuerySpec.All, TestContext.Current.CancellationToken)).Should().HaveCount(1);
    }

    [Fact]
    public async Task A_failed_rebuild_leaves_the_state_not_projected()
    {
        var raw = new InMemoryRawStore();
        var hints = new InMemoryFieldHintSource();
        hints.Declare(new FormTypeHints(Qc, Table, [new FieldHint("lot", ColumnType.Text)]));
        var state = new InMemoryProjectionState();
        var projector = new Projector(raw, new HintSchemaProposer(hints), new ThrowingProjectionStore(), state);
        await new IntakeService(raw, hints).AcceptAsync(Qc, DocumentBody.Parse("""{"lot":"L-1"}"""), cancellationToken: TestContext.Current.CancellationToken);

        var act = () => projector.ProjectAsync(Qc);

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await state.GetAsync(Qc, TestContext.Current.CancellationToken)).Should().BeNull("a failed rebuild must not leave a projected stamp");
    }

    [Fact]
    public async Task A_clear_failure_does_not_replace_the_rebuild_failure()
    {
        var raw = new InMemoryRawStore();
        var hints = new InMemoryFieldHintSource();
        hints.Declare(new FormTypeHints(Qc, Table, [new FieldHint("lot", ColumnType.Text)]));
        var state = new ThrowingProjectionState(new TimeoutException("state store unreachable"));
        var projector = new Projector(raw, new HintSchemaProposer(hints), new ThrowingProjectionStore(), state);
        await new IntakeService(raw, hints).AcceptAsync(Qc, DocumentBody.Parse("""{"lot":"L-1"}"""), cancellationToken: TestContext.Current.CancellationToken);

        var act = () => projector.ProjectAsync(Qc);

        // The durable state shares the store's connection pool, so the outage that failed the rebuild
        // is likely to fail the cleanup too. The caller must still see the rebuild failure — a cleanup
        // exception replacing it would hide the original cause entirely.
        var thrown = (await act.Should().ThrowAsync<InvalidOperationException>()).Which;
        thrown.Message.Should().Contain("bulk insert failed");
        thrown.Data[Projector.ClearFailureDataKey].Should().BeOfType<TimeoutException>(
            "the cleanup failure must travel with the original cause, not vanish");
    }

    [Fact]
    public async Task A_failed_rebuild_with_working_cleanup_carries_no_clear_failure()
    {
        var raw = new InMemoryRawStore();
        var hints = new InMemoryFieldHintSource();
        hints.Declare(new FormTypeHints(Qc, Table, [new FieldHint("lot", ColumnType.Text)]));
        var projector = new Projector(raw, new HintSchemaProposer(hints), new ThrowingProjectionStore(), new InMemoryProjectionState());
        await new IntakeService(raw, hints).AcceptAsync(Qc, DocumentBody.Parse("""{"lot":"L-1"}"""), cancellationToken: TestContext.Current.CancellationToken);

        var act = () => projector.ProjectAsync(Qc);

        var thrown = (await act.Should().ThrowAsync<InvalidOperationException>()).Which;
        thrown.Data.Contains(Projector.ClearFailureDataKey).Should().BeFalse();
    }

    [Fact]
    public async Task A_document_arriving_mid_run_is_left_for_the_next_projection()
    {
        var h = new Harness();
        h.DeclareQcHints();
        await h.Accept("""{"lot":"L-1","qty":1}""");
        await h.Accept("""{"lot":"L-2","qty":2}""");
        var head = await h.Raw.HeadAsync(Qc, TestContext.Current.CancellationToken);
        await h.Accept("""{"lot":"L-3","qty":3}"""); // lands after the run's head was captured

        // Intake never blocks on projection, so documents keep landing while a run streams raw. A store
        // whose stream is not snapshot-isolated will hand those later documents to the run — the port
        // promises no isolation, so the projector must bound the run itself.
        var live = new StreamsPastCapturedHead(h.Raw, head);
        var result = await new Projector(live, new HintSchemaProposer(h.Hints), h.Store, h.State).ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Inserted.Should().Be(2, "only the documents at or below the captured head belong to this run");
        var lots = (await h.Store.QueryAsync(Table, QuerySpec.All, TestContext.Current.CancellationToken)).Select(row => row["lot"]);
        lots.Should().BeEquivalentTo(["L-1", "L-2"]);
        (await h.State.GetAsync(Qc, TestContext.Current.CancellationToken))?.Watermark.Should().Be(head,
            "the recorded watermark must describe the rows actually written, not raw's later head");
    }

    [Fact]
    public async Task The_next_projection_picks_up_what_the_previous_run_left()
    {
        var h = new Harness();
        h.DeclareQcHints();
        await h.Accept("""{"lot":"L-1","qty":1}""");
        var head = await h.Raw.HeadAsync(Qc, TestContext.Current.CancellationToken);
        await h.Accept("""{"lot":"L-2","qty":2}""");
        var live = new StreamsPastCapturedHead(h.Raw, head);
        await new Projector(live, new HintSchemaProposer(h.Hints), h.Store, h.State).ProjectAsync(Qc, TestContext.Current.CancellationToken);

        // Bounding a run defers the straggler, it does not drop it.
        var second = await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        second.Inserted.Should().Be(1, "the next run reads from where the bounded one stopped");
        (await h.Store.QueryAsync(Table, QuerySpec.All, TestContext.Current.CancellationToken)).Should().HaveCount(2);
        (await h.State.GetAsync(Qc, TestContext.Current.CancellationToken))?.Watermark.Should().Be(new Watermark(2));
    }

    [Fact]
    public async Task The_recorded_stamp_fingerprints_the_projected_shape_of_the_declaration()
    {
        var h = new Harness();
        h.DeclareQcHints();
        await h.Accept("""{"lot":"L-1","qty":1}""");

        await h.Projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        var declared = new TableSchema(Table,
        [
            new ColumnDef("lot", ColumnType.Text, Nullable: false),
            new ColumnDef("qty", ColumnType.Integer, Nullable: true),
        ]);
        var stamp = await h.State.GetAsync(Qc, TestContext.Current.CancellationToken);
        stamp!.TableName.Should().Be(Table);
        // Status evaluation compares against the proposer's output, which never carries the system
        // columns — so both sides fold them in through the same function, and a change to them reads
        // as a shape change rather than as a permanent drift.
        stamp.SchemaFingerprint.Should().Be(ProjectedShape.Fingerprint(declared));
        stamp.SchemaFingerprint.Should().NotBe(declared.Fingerprint(), "the system columns are part of the projected shape");
    }

    /// <summary>
    /// A raw store that reports a fixed head but streams everything it currently holds — standing in
    /// for a backend whose stream is not snapshot-isolated, where documents that arrive mid-run show up
    /// in the same enumeration. The in-memory store copies its log before yielding, so it can never
    /// exercise the projector's bound on its own.
    /// </summary>
    private sealed class StreamsPastCapturedHead(IRawStore inner, Watermark capturedHead) : IRawStore
    {
        public Task<IReadOnlyList<StoredDocument>> EraseAsync(FormTypeRef type, ErasureTarget target, string reason, CancellationToken cancellationToken = default)
            => inner.EraseAsync(type, target, reason, cancellationToken);

        public IAsyncEnumerable<StoredDocument> StreamAsync(FormTypeRef type, Watermark after, CancellationToken cancellationToken = default)
            => inner.StreamAsync(type, after, cancellationToken);

        public Task<Watermark> HeadAsync(FormTypeRef type, CancellationToken cancellationToken = default)
            => Task.FromResult(capturedHead);

        public Task<StoredDocument> AppendAsync(FormTypeRef type, DocumentId id, DocumentBody body, RecordKey? key = null, CancellationToken cancellationToken = default)
            => inner.AppendAsync(type, id, body, key, cancellationToken: cancellationToken);
        public Task<StoredDocument> RetireAsync(FormTypeRef type, DocumentId id, RecordKey key, CancellationToken cancellationToken = default)
            => inner.RetireAsync(type, id, key, cancellationToken);
        public Task<StoredDocument> AppendAsync(FormTypeRef type, RawAppend append, CancellationToken cancellationToken = default)
            => inner.AppendAsync(type, append, cancellationToken);
        public Task<IReadOnlyList<StoredDocument>> AppendManyAsync(FormTypeRef type, IReadOnlyList<RawAppend> appends, CancellationToken cancellationToken = default)
            => inner.AppendManyAsync(type, appends, cancellationToken);
        public Task<StoredDocument?> GetAsync(DocumentId id, CancellationToken cancellationToken = default)
            => inner.GetAsync(id, cancellationToken);
    }

    /// <summary>A projection state whose cleanup path is down — standing in for a durable state store
    /// hit by the same outage that failed the rebuild (shared connection pool).</summary>
    private sealed class ThrowingProjectionState(Exception failure) : IProjectionState
    {
        public Task<ProjectionStamp?> GetAsync(FormTypeRef type, CancellationToken cancellationToken = default)
            => Task.FromResult<ProjectionStamp?>(null);
        public Task SetProjectedAsync(FormTypeRef type, ProjectionStamp stamp, IReadOnlyList<ProjectionSkip> skips, IReadOnlyList<ProjectionFieldSkip> fieldSkips, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task<bool> ApplyProjectedDeltaAsync(FormTypeRef type, Watermark expectedWatermark, ProjectionStamp stamp, IReadOnlyCollection<RecordKey> withdrawnKeys, IReadOnlyCollection<DocumentId> withdrawnDocuments, IReadOnlyList<ProjectionSkip> addedSkips, IReadOnlyList<ProjectionFieldSkip> addedFieldSkips, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
        public Task<IReadOnlyList<ProjectionSkip>> GetSkipsAsync(FormTypeRef type, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ProjectionSkip>>([]);
        public Task<IReadOnlyList<ProjectionFieldSkip>> GetFieldSkipsAsync(FormTypeRef type, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ProjectionFieldSkip>>([]);
        public Task ClearAsync(FormTypeRef type, CancellationToken cancellationToken = default)
            => Task.FromException(failure);
        // The same outage that fails the cleanup fails the fallback too — the worst case, where the
        // original rebuild cause must still be what the caller sees.
        public Task MarkUnverifiedAsync(FormTypeRef type, CancellationToken cancellationToken = default)
            => Task.FromException(failure);

        public Task BeginChangeAsync(FormTypeRef type, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> ChangePendingAsync(FormTypeRef type, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<IReadOnlyList<FormTypeRef>> MarkInterruptedUnverifiedAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<FormTypeRef>>([]);
    }

    private sealed class ThrowingProjectionStore : IProjectionStore
    {
        public Task<bool> TableExistsAsync(string tableName, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task DropTableAsync(string tableName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CreateTableAsync(TableSchema schema, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ShapeTableAsync(TableSchema schema, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<int> BulkInsertAsync(string tableName, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("bulk insert failed");
        public Task<int> ReplaceRowsAsync(string tableName, IReadOnlyCollection<RecordKey> removeKeys, IReadOnlyCollection<DocumentId> removeDocuments, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("bulk insert failed");
        public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryAsync(string tableName, QuerySpec spec, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<IReadOnlyDictionary<string, object?>>>([]);

        public Task<IReadOnlyList<AggregateGroup>> AggregateAsync(string tableName, AggregateSpec spec, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AggregateGroup>>([]);
    }
}
