using System.Text.Json;
using Formbase.Core.InMemory;
using Formbase.Core.Primitives;
using Formbase.Core.Projection;
using Formbase.Core.Query;
using Formbase.Core.Schema;

namespace Formbase.Core.Tests.Schema;

/// <summary>
/// A source key names where a field is read from: one top-level member, or a JSON Pointer (RFC 6901) into
/// nested objects and arrays. The projection, a section's parent key and the declaration checks all read it
/// through <see cref="SourceKeys"/>, so a nested event's fields project like flat ones.
/// </summary>
public sealed class SourceKeysTests
{
    private static readonly FormTypeRef Event = FormTypeRef.Create("event");

    private static JsonElement Json(string json) => JsonElement.Parse(json);

    private static string? Read(string json, string key) =>
        SourceKeys.TryResolve(Json(json), key, out var value) ? value.GetRawText() : null;

    [Theory]
    [InlineData("""{"a":1}""", "a", "1")]
    [InlineData("""{"a":1}""", "/a", "1")]
    [InlineData("""{"commit":{"collection":"app.post"}}""", "/commit/collection", "\"app.post\"")]
    [InlineData("""{"tags":["x","y"]}""", "/tags/1", "\"y\"")]
    [InlineData("""{"a/b":1}""", "/a~1b", "1")]
    [InlineData("""{"m~n":1}""", "/m~0n", "1")]
    [InlineData("""{"~1":1}""", "/~01", "1")]
    [InlineData("""{"":1}""", "/", "1")]
    [InlineData("""{"a":null}""", "/a", "null")]
    public void A_key_reads_the_value_it_points_at(string json, string key, string expected) =>
        Read(json, key).Should().Be(expected);

    [Theory]
    [InlineData("""{"a":1}""", "b")]
    [InlineData("""{"a":1}""", "/a/b")]
    [InlineData("""{"tags":["x"]}""", "/tags/1")]
    [InlineData("""{"tags":["x","y"]}""", "/tags/01")]
    [InlineData("""{"tags":["x"]}""", "/tags/-")]
    [InlineData("""{"/a":1}""", "/a")]
    [InlineData("""[1]""", "a")]
    public void A_key_the_document_does_not_reach_reads_nothing(string json, string key) =>
        Read(json, key).Should().BeNull();

    [Fact]
    public void A_name_that_looks_like_a_pointer_is_read_as_a_name()
    {
        var key = SourceKeys.ForMember("/a~b");

        key.Should().Be("/~1a~0b");
        Read("""{"/a~b":1}""", key).Should().Be("1");
        new ColumnDef("/a~b", ColumnType.Integer).ExtractionKey.Should().Be(key, "a column with no source key reads its own name");
    }

    [Theory]
    [InlineData("/a~")]
    [InlineData("/a~2")]
    [InlineData(" ")]
    public void A_malformed_key_is_refused_at_declaration(string key)
    {
        var field = () => new FieldHint("f", ColumnType.Text, SourceKey: key);
        var column = () => new ColumnDef("f", ColumnType.Text, SourceKey: key);

        field.Should().Throw<ArgumentException>();
        column.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task A_nested_member_projects_like_a_top_level_one()
    {
        var raw = new InMemoryRawStore();
        var hints = new InMemoryFieldHintSource();
        hints.Declare(new FormTypeHints(Event, "events",
        [
            new FieldHint("did", ColumnType.Text, Nullable: false),
            new FieldHint("collection", ColumnType.Text, SourceKey: "/commit/collection"),
            new FieldHint("operation", ColumnType.Text, SourceKey: "/commit/operation"),
            new FieldHint("first_tag", ColumnType.Text, SourceKey: "/commit/record/tags/0"),
        ]));
        var store = new InMemoryProjectionStore();
        var projector = new Projector(raw, new HintSchemaProposer(hints), store, new InMemoryProjectionState());
        var ct = TestContext.Current.CancellationToken;
        await raw.AppendAsync(Event, DocumentId.New(), DocumentBody.Parse(
            """{"did":"u1","commit":{"collection":"app.post","operation":"create","record":{"tags":["a","b"]}}}"""), cancellationToken: ct);
        await raw.AppendAsync(Event, DocumentId.New(), DocumentBody.Parse(
            """{"did":"u2","commit":{"collection":"app.like"}}"""), cancellationToken: ct);
        await raw.AppendAsync(Event, DocumentId.New(), DocumentBody.Parse(
            """{"did":"u3","commit":"not an object"}"""), cancellationToken: ct);

        var result = await projector.ProjectAsync(Event, ct);

        result.Inserted.Should().Be(3, "a nullable field the document does not reach is empty, as a missing top-level one is");
        var rows = (await store.QueryAsync("events", QuerySpec.All, ct)).OrderBy(r => (string)r["did"]!, StringComparer.Ordinal).ToList();
        rows.Select(r => r["collection"]).Should().Equal(new object?[] { "app.post", "app.like", null });
        rows.Select(r => r["operation"]).Should().Equal(new object?[] { "create", null, null });
        rows.Select(r => r["first_tag"]).Should().Equal(new object?[] { "a", null, null });
    }

    [Fact]
    public void A_section_key_field_read_from_a_pointer_is_refused()
    {
        var order = new FormTypeHints(FormTypeRef.Create("order"), "orders",
            [new FieldHint("order_no", ColumnType.Text, SourceKey: "/head/no")],
            [new RelationHint("lines", RelationKind.Child, FormTypeRef.Create("line"), "order_no", "lines")]);
        var line = new FormTypeHints(FormTypeRef.Create("line"), "lines",
            [new FieldHint("order_no", ColumnType.Text, SourceKey: "/order/no")]);

        var section = () => SectionDef.From(new SectionSource(order, order.Relations![0]), line);

        section.Should().Throw<ArgumentException>().WithMessage("*top-level member name*");
    }

    [Fact]
    public async Task A_section_parent_key_may_be_read_from_a_pointer()
    {
        var order = new FormTypeHints(FormTypeRef.Create("order"), "orders",
            [new FieldHint("order_no", ColumnType.Text, SourceKey: "/head/no")],
            [new RelationHint("lines", RelationKind.Child, FormTypeRef.Create("line"), "order_no", "lines")]);
        var line = new FormTypeHints(FormTypeRef.Create("line"), "lines",
            [new FieldHint("order_no", ColumnType.Text), new FieldHint("product", ColumnType.Text)]);
        var section = SectionDef.From(new SectionSource(order, order.Relations![0]), line);
        var parent = await new InMemoryRawStore().AppendAsync(FormTypeRef.Create("order"), DocumentId.New(),
            DocumentBody.Parse("""{"head":{"no":"A-7"},"lines":[{"product":"bolt"}]}"""), cancellationToken: TestContext.Current.CancellationToken);

        var rows = SectionRows.Expand(parent, section).Rows;

        rows.Should().ContainSingle().Which.Body.GetProperty("order_no").GetString().Should().Be("A-7");
    }

    [Fact]
    public async Task A_field_its_sender_renamed_stays_one_column()
    {
        var (projector, store, raw) = Declared(new FieldHint("quantity", ColumnType.Integer, FormerSourceKeys: ["qty", "/line/qty"]));
        foreach (var json in new[]
        {
            """{"n":1,"quantity":10}""",
            """{"n":2,"qty":20}""",
            """{"n":3,"line":{"qty":30}}""",
            """{"n":4,"quantity":null,"qty":40}""",
            """{"n":5,"quantity":50,"qty":51}""",
            """{"n":6}""",
            """{"n":7,"quantity":"many","qty":70}""",
        })
        {
            await raw.AppendAsync(Event, DocumentId.New(), DocumentBody.Parse(json), cancellationToken: TestContext.Current.CancellationToken);
        }

        var result = await projector.ProjectAsync(Event, TestContext.Current.CancellationToken);

        var rows = await store.QueryAsync("events", QuerySpec.All, TestContext.Current.CancellationToken);
        rows.OrderBy(r => (long)r["n"]!).Select(r => r["quantity"]).Should().Equal(
            new object?[] { 10L, 20L, 30L, null, 50L, null, null },
            "a null is an answer, and a value the column cannot hold is reported rather than passed over for an older one");
        result.AbsentFieldCounts.Should().Contain("quantity", 1, "only the sixth document carries it under none of its names");
        result.SkippedFields.Should().ContainSingle().Which.Field.Should().Be("quantity");
        result.UndeclaredFields.Should().BeEmpty("a field read under a former key is read");
    }

    [Fact]
    public async Task A_number_its_sender_used_to_write_as_text_is_read_when_the_field_says_so()
    {
        string[] written = ["21.5", "\"21.5\"", "\"-3e2\"", "\"1,234\"", "\"21,5\"", "\"007\"", "\"+5\"", "\" 21.5\"", "\"21.5\\n\"", "\"\"", "\"n/a\"", "\"1e-30\"", "null"];
        var ct = TestContext.Current.CancellationToken;
        async Task<(object?[] Values, ProjectionResult Result)> ReadAsync(FieldHint field)
        {
            var (projector, store, raw) = Declared(field);
            for (var n = 0; n < written.Length; n++)
            {
                await raw.AppendAsync(Event, DocumentId.New(), DocumentBody.Parse($$"""{"n":{{n}},"t":{{written[n]}}}"""), cancellationToken: ct);
            }

            var result = await projector.ProjectAsync(Event, ct);
            return ([.. (await store.QueryAsync("events", QuerySpec.All, ct)).OrderBy(r => (long)r["n"]!).Select(r => r["t"])], result);
        }

        var (read, reading) = await ReadAsync(new FieldHint("t", ColumnType.Decimal, NumberAsText: true));
        read[..3].Should().Equal(21.5m, 21.5m, -300m);
        read[3..].Should().OnlyContain(v => v == null, "text that is not a number as JSON writes one is never guessed at");
        reading.SkippedFields.Should().HaveCount(9);

        var (plain, refusing) = await ReadAsync(new FieldHint("t", ColumnType.Decimal));
        plain.Count(v => v is not null).Should().Be(1, "a field that does not say so reads numbers only");
        refusing.SkippedFields.Count(s => s.Reason.Contains("numberAsText", StringComparison.Ordinal)).Should().Be(3, "the skip names the option where it would help");

        var (whole, _) = await ReadAsync(new FieldHint("t", ColumnType.Integer, NumberAsText: true));
        whole.Where(v => v is not null).Should().Equal(-300L);
    }

    [Theory]
    [InlineData(ColumnType.Text)]
    [InlineData(ColumnType.Date)]
    [InlineData(ColumnType.Jsonb)]
    public void Reading_a_number_from_text_is_refused_where_there_is_no_number_to_read(ColumnType type)
    {
        var act = () => new FieldHint("a", type, NumberAsText: true);

        act.Should().Throw<ArgumentException>();
        new TableSchema("t", [new ColumnDef("a", ColumnType.Decimal, NumberAsText: true)]).Fingerprint()
            .Should().NotBe(new TableSchema("t", [new ColumnDef("a", ColumnType.Decimal)]).Fingerprint());
    }

    [Fact]
    public async Task A_section_follows_its_parents_key_through_a_rename()
    {
        var line = FormTypeRef.Create("line");
        var raw = new InMemoryRawStore();
        var hints = new InMemoryFieldHintSource();
        hints.Declare(new FormTypeHints(Event, "events",
            [new FieldHint("orderNo", ColumnType.Text, FormerSourceKeys: ["order_no"])],
            [new RelationHint("lines", RelationKind.Child, line, "orderNo", "lines")]));
        hints.Declare(new FormTypeHints(line, "lines", [new FieldHint("orderNo", ColumnType.Text), new FieldHint("item", ColumnType.Text)]));
        var store = new InMemoryProjectionStore();
        var projector = new Projector(raw, new HintSchemaProposer(hints), store, new InMemoryProjectionState());
        var ct = TestContext.Current.CancellationToken;
        await raw.AppendAsync(Event, DocumentId.New(), DocumentBody.Parse("""{"order_no":"A","lines":[{"item":"x"}]}"""), cancellationToken: ct);
        await raw.AppendAsync(Event, DocumentId.New(), DocumentBody.Parse("""{"orderNo":"B","lines":[{"item":"y"}]}"""), cancellationToken: ct);

        await projector.ProjectAsync(line, ct);

        (await store.QueryAsync("lines", QuerySpec.All, ct)).Select(r => ((string?)r["orderNo"], (string?)r["item"]))
            .Should().BeEquivalentTo([("A", "x"), ("B", "y")]);
        var onTheSection = () => SectionDef.From(
            new SectionSource(new FormTypeHints(Event, "events", [new FieldHint("orderNo", ColumnType.Text)]), new RelationHint("lines", RelationKind.Child, line, "orderNo", "lines")),
            new FormTypeHints(line, "lines", [new FieldHint("orderNo", ColumnType.Text, FormerSourceKeys: ["order_no"])]));
        onTheSection.Should().Throw<ArgumentException>().WithMessage("*former keys belong on the parent's field*");
    }

    [Fact]
    public void Former_keys_move_the_fingerprint_only_when_declared()
    {
        static string Of(params string[]? former) => new TableSchema("t", [new ColumnDef("a", ColumnType.Text, FormerSourceKeys: former)]).Fingerprint();

        Of([]).Should().Be(Of(null), "none is none");
        Of("b").Should().NotBe(Of(null));
        Of("b", "c").Should().NotBe(Of("c", "b"), "their order decides what is read");
    }

    [Theory]
    [InlineData("a")]
    [InlineData("b", "b")]
    [InlineData(" ")]
    [InlineData("/x~2")]
    public void A_former_key_named_twice_or_unreadable_is_refused(params string[] former)
    {
        var act = () => new FieldHint("a", ColumnType.Text, FormerSourceKeys: former);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Former_keys_are_stored_and_a_field_stored_before_them_reads_back_without_any()
    {
        DeclarationJson.DeserializeFields(DeclarationJson.SerializeFields([new FieldHint("a", ColumnType.Text, FormerSourceKeys: ["b", "c"])]))
            .Should().ContainSingle().Which.FormerSourceKeys.Should().Equal("b", "c");
        DeclarationJson.DeserializeFields(DeclarationJson.SerializeFields([new FieldHint("a", ColumnType.Decimal, NumberAsText: true)]))
            .Should().ContainSingle().Which.NumberAsText.Should().BeTrue();
        DeclarationJson.DeserializeFields("""[{"Name":"a","Type":"Text","Nullable":true,"SourceKey":"x"}]""")
            .Should().ContainSingle().Which.Should().Be(new FieldHint("a", ColumnType.Text, SourceKey: "x"));
    }

    private static (Projector Projector, InMemoryProjectionStore Store, InMemoryRawStore Raw) Declared(FieldHint field)
    {
        var raw = new InMemoryRawStore();
        var hints = new InMemoryFieldHintSource();
        hints.Declare(new FormTypeHints(Event, "events", [new FieldHint("n", ColumnType.Integer), field]));
        var store = new InMemoryProjectionStore();
        return (new Projector(raw, new HintSchemaProposer(hints), store, new InMemoryProjectionState()), store, raw);
    }
}
