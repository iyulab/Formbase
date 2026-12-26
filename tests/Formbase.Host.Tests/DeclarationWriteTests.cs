using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Formbase.Host.Tests;

/// <summary>
/// Putting a declaration in force over HTTP.
/// <para>
/// The instance owns the declaration, so replacing one is a write two consumers can race. The
/// version check is what makes that safe, and its value is entirely in the case it refuses: a blind
/// overwrite succeeds, reports success, and leaves the other consumer's shape gone with nothing
/// saying so.
/// </para>
/// <para>
/// The other half is what a write does to an existing projection. A shape change makes it stale
/// without any document arriving — the axis the watermarks cannot show, and one no test reached
/// until there was a way to change a shape through the surface.
/// </para>
/// </summary>
public sealed class DeclarationWriteTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly HttpClient _client;

    public DeclarationWriteTests(WebApplicationFactory<Program> factory)
    {
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task A_first_declaration_is_created_and_reads_back()
    {
        var type = NewFormType();

        var response = await DeclareAsync(type, Declaration(type, version: 1));

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var declaration = (await ReadAsync(response)).GetProperty("declaration");
        declaration.GetProperty("declarationVersion").GetInt32().Should().Be(1);
        declaration.GetProperty("fields")[0].GetProperty("name").GetString().Should().Be("total");

        var readBack = await ReadAsync(await _client.GetAsync($"/formtypes/{type}/declaration", TestContext.Current.CancellationToken));
        readBack.GetProperty("tableName").GetString().Should().Be(declaration.GetProperty("tableName").GetString());
    }

    [Fact]
    public async Task Replacing_a_declaration_needs_the_version_it_replaces()
    {
        var type = NewFormType();
        await DeclareAsync(type, Declaration(type, version: 1));

        var replaced = await DeclareAsync(type, Declaration(type, version: 2, expected: 1));

        replaced.StatusCode.Should().Be(HttpStatusCode.OK, "a replacement is not a creation");
        (await ReadAsync(replaced)).GetProperty("declaration")
            .GetProperty("declarationVersion").GetInt32().Should().Be(2);
    }

    /// <summary>
    /// The race this exists for: two consumers read version 1, both write. The second must be
    /// refused rather than silently winning.
    /// </summary>
    [Fact]
    public async Task A_second_writer_expecting_the_version_it_read_is_refused()
    {
        var type = NewFormType();
        await DeclareAsync(type, Declaration(type, version: 1));
        await DeclareAsync(type, Declaration(type, version: 2, expected: 1));

        var stale = await DeclareAsync(type, Declaration(type, version: 99, expected: 1));

        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await ReadAsync(stale);
        problem.GetProperty("type").GetString().Should().Be("/problems/declaration-version-conflict");
        problem.GetProperty("detail").GetString().Should().Contain("2",
            "the caller has to be told which version is actually in force");
    }

    /// <summary>
    /// The race itself, not the sequence: every request read version 1 and names it, all in flight at
    /// once. Exactly one may land — a check made before the write lets all of them pass it.
    /// </summary>
    [Fact]
    public async Task Writers_racing_on_the_version_they_all_read_leave_exactly_one_winner()
    {
        var type = NewFormType();
        await DeclareAsync(type, Declaration(type, version: 1));

        const int Writers = 16;
        using var gate = new ManualResetEventSlim(false);
        var racing = Enumerable.Range(0, Writers).Select(i => Task.Run(async () =>
        {
            gate.Wait(TestContext.Current.CancellationToken);
            using var response = await DeclareAsync(type, Declaration(type, version: 2 + i, expected: 1));
            return response.StatusCode;
        })).ToArray();
        gate.Set();
        var outcomes = await Task.WhenAll(racing);

        outcomes.Count(code => code == HttpStatusCode.OK).Should().Be(1, "one writer replaced version 1; the rest read a version that was gone");
        outcomes.Count(code => code == HttpStatusCode.Conflict).Should().Be(Writers - 1);
    }

    /// <summary>
    /// A JSON <c>null</c> where the contract lists an object is a fault in the request, not in the server:
    /// it answers as one, never with a 500 that reads as an outage to a caller who would retry it.
    /// </summary>
    [Theory]
    [InlineData("\"fields\":[null]")]
    [InlineData("\"fields\":[{\"name\":\"total\",\"type\":\"integer\"}],\"relations\":[null]")]
    [InlineData("\"fields\":[{\"name\":\"total\",\"type\":\"integer\"}],\"indexes\":[null]")]
    public async Task A_null_where_an_object_belongs_is_an_invalid_declaration(string members)
    {
        var type = NewFormType();
        var body = $$"""{"tableName":"declared_{{type}}","declarationVersion":1,{{members}}}""";

        using var response = await _client.PutAsync(
            $"/formtypes/{type}/declaration",
            new StringContent(body, Encoding.UTF8, "application/json"),
            TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Half of a surrogate pair parses as JSON and is not text. In a declaration — as a name, a type or a member's own
    /// name — it is the sender's mistake and answers as one.
    /// </summary>
    [Theory]
    [InlineData("""{"tableName":"t\ud800","declarationVersion":1,"fields":[{"name":"total","type":"integer"}]}""")]
    [InlineData("""{"tableName":"declared_x","declarationVersion":1,"fields":[{"name":"to\ud800tal","type":"integer"}]}""")]
    [InlineData("""{"tableName":"declared_x","declarationVersion":1,"fields":[{"name":"total","type":"\ud800"}]}""")]
    [InlineData("""{"tableName":"declared_x","declarationVersion":1,"\ud800":1,"fields":[{"name":"total","type":"integer"}]}""")]
    public async Task Half_of_a_surrogate_pair_in_a_declaration_is_the_senders_mistake(string body)
    {
        var type = NewFormType();

        using var response = await _client.PutAsync(
            $"/formtypes/{type}/declaration",
            new StringContent(body, Encoding.UTF8, "application/json"),
            TestContext.Current.CancellationToken);

        ((int)response.StatusCode).Should().BeInRange(400, 499, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Replacing_without_naming_a_version_is_refused()
    {
        var type = NewFormType();
        await DeclareAsync(type, Declaration(type, version: 1));

        var blind = await DeclareAsync(type, Declaration(type, version: 2));

        blind.StatusCode.Should().Be(HttpStatusCode.Conflict,
            "a blind overwrite is how one consumer silently discards another's declaration");
    }

    [Fact]
    public async Task Expecting_a_version_that_was_never_declared_is_refused()
    {
        var type = NewFormType();
        var response = await DeclareAsync(type, Declaration(type, version: 2, expected: 1));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict,
            "the caller believes a declaration is in force; it is not, and creating one would " +
            "confirm a belief that is wrong");
    }

    /// <summary>
    /// The shape axis of staleness. No document arrives, no watermark moves, and the projection is
    /// nonetheless out of date — which is exactly why the write reports it.
    /// </summary>
    [Fact]
    public async Task Changing_a_shape_leaves_an_existing_projection_stale()
    {
        var type = NewFormType();
        await DeclareAsync(type, Declaration(type, version: 1));
        await AcceptAsync(type, """{"total":1}""");
        (await ReadAsync(await _client.PostAsync($"/formtypes/{type}/projection", null, TestContext.Current.CancellationToken)))
            .GetProperty("projected").GetBoolean().Should().BeTrue();

        var response = await DeclareAsync(type, Declaration(type, version: 2, expected: 1, extraField: "amount"));

        var projection = (await ReadAsync(response)).GetProperty("projection");
        projection.GetProperty("state").GetString().Should().Be("stale",
            "the declaration moved on from what was built, and no watermark records that");
        projection.GetProperty("projectedWatermark").GetInt64().Should()
            .Be(projection.GetProperty("rawHead").GetInt64(),
                "nothing was appended — the watermarks agree and the projection is still stale, " +
                "which is the whole point of tracking the shape separately");
    }

    /// <summary>
    /// Two form types projecting into one table would each rebuild it from their own documents, and a
    /// query of either would read the other's rows. The second declaration is refused, the first stays.
    /// </summary>
    [Fact]
    public async Task A_table_another_form_type_projects_into_is_refused()
    {
        var owner = NewFormType();
        var other = NewFormType();
        var table = $"shared_{owner}";
        (await DeclareAsync(owner, Declaration(owner, version: 1, tableName: table))).Dispose();

        var response = await DeclareAsync(other, Declaration(other, version: 1, tableName: table.ToUpperInvariant()));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, "case does not make it another table on every store");
        var problem = await ReadAsync(response);
        problem.GetProperty("type").GetString().Should().Be("/problems/table-name-in-use");
        problem.GetProperty("detail").GetString().Should().Contain(owner, "the caller has to be told who holds the table");

        (await _client.GetAsync($"/formtypes/{other}/declaration", TestContext.Current.CancellationToken))
            .StatusCode.Should().Be(HttpStatusCode.NotFound, "nothing was stored for the refused form type");
        (await ReadAsync(await _client.GetAsync($"/formtypes/{owner}/declaration", TestContext.Current.CancellationToken)))
            .GetProperty("tableName").GetString().Should().Be(table);
    }

    [Fact]
    public async Task A_table_name_in_the_engines_reserved_namespace_is_refused()
    {
        var type = NewFormType();

        var response = await DeclareAsync(type, Declaration(type, version: 1, tableName: "FB_raw_documents"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await ReadAsync(response);
        problem.GetProperty("type").GetString().Should().Be("/problems/invalid-declaration");
        problem.GetProperty("detail").GetString().Should().Contain("fb_");
    }

    [Theory]
    [InlineData("fb_record_key")]
    [InlineData("FB_doc_id")]
    public async Task A_field_name_in_the_engines_reserved_namespace_is_refused_and_nothing_is_stored(string fieldName)
    {
        var type = NewFormType();

        var response = await DeclareAsync(type, Declaration(type, version: 1, extraField: fieldName));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await ReadAsync(response);
        problem.GetProperty("type").GetString().Should().Be("/problems/invalid-declaration");
        problem.GetProperty("detail").GetString().Should().Contain(fieldName).And.Contain("fb_")
            .And.NotContain("Parameter", "the name of the code's parameter is not what the caller has to fix");
        (await _client.GetAsync($"/formtypes/{type}/declaration", TestContext.Current.CancellationToken))
            .StatusCode.Should().Be(HttpStatusCode.NotFound, "a refused declaration stores nothing");
    }

    [Fact]
    public async Task A_declaration_that_would_build_nothing_is_refused()
    {
        var response = await _client.PutAsJsonAsync(
            $"/formtypes/{NewFormType()}/declaration",
            new { tableName = "t", declarationVersion = 1, fields = Array.Empty<object>() }, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadAsync(response)).GetProperty("type").GetString()
            .Should().Be("/problems/invalid-declaration");
    }

    [Fact]
    public async Task A_form_business_name_is_stored_and_read_back_and_a_blank_one_is_refused()
    {
        var type = NewFormType();
        var named = await _client.PutAsJsonAsync(
            $"/formtypes/{type}/declaration",
            new { tableName = $"t_{type}", declarationVersion = 1, businessName = "설비 점검일지", fields = new[] { new { name = "lot_no", type = "text" } } },
            TestContext.Current.CancellationToken);
        named.StatusCode.Should().Be(HttpStatusCode.Created, await named.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var read = await ReadAsync(await _client.GetAsync($"/formtypes/{type}/declaration", TestContext.Current.CancellationToken));
        read.GetProperty("businessName").GetString().Should().Be("설비 점검일지");

        var blank = await _client.PutAsJsonAsync(
            $"/formtypes/{NewFormType()}/declaration",
            new { tableName = "t", declarationVersion = 1, businessName = " ", fields = new[] { new { name = "lot_no", type = "text" } } },
            TestContext.Current.CancellationToken);
        blank.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadAsync(blank)).GetProperty("type").GetString().Should().Be("/problems/invalid-declaration");
    }

    [Fact]
    public async Task A_business_name_is_stored_and_read_back_and_a_blank_one_is_refused()
    {
        var type = NewFormType();
        var named = await _client.PutAsJsonAsync(
            $"/formtypes/{type}/declaration",
            new { tableName = $"t_{type}", declarationVersion = 1, fields = new[] { new { name = "lot_no", type = "text", businessName = "로트 번호" } } },
            TestContext.Current.CancellationToken);
        named.StatusCode.Should().Be(HttpStatusCode.Created, await named.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var read = await ReadAsync(await _client.GetAsync($"/formtypes/{type}/declaration", TestContext.Current.CancellationToken));
        read.GetProperty("fields")[0].GetProperty("businessName").GetString().Should().Be("로트 번호");

        var blank = await _client.PutAsJsonAsync(
            $"/formtypes/{NewFormType()}/declaration",
            new { tableName = "t", declarationVersion = 1, fields = new[] { new { name = "lot_no", type = "text", businessName = " " } } },
            TestContext.Current.CancellationToken);
        blank.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadAsync(blank)).GetProperty("type").GetString().Should().Be("/problems/invalid-declaration");
    }

    [Fact]
    public async Task A_pointer_source_key_is_stored_and_read_back_and_a_malformed_one_is_refused()
    {
        var type = NewFormType();
        var nested = await _client.PutAsJsonAsync(
            $"/formtypes/{type}/declaration",
            new { tableName = $"t_{type}", declarationVersion = 1, fields = new[] { new { name = "collection", type = "text", sourceKey = "/commit/collection" } } },
            TestContext.Current.CancellationToken);
        nested.StatusCode.Should().Be(HttpStatusCode.Created, await nested.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var read = await ReadAsync(await _client.GetAsync($"/formtypes/{type}/declaration", TestContext.Current.CancellationToken));
        read.GetProperty("fields")[0].GetProperty("sourceKey").GetString().Should().Be("/commit/collection");

        var malformed = await _client.PutAsJsonAsync(
            $"/formtypes/{NewFormType()}/declaration",
            new { tableName = "t", declarationVersion = 1, fields = new[] { new { name = "collection", type = "text", sourceKey = "/commit~2x" } } },
            TestContext.Current.CancellationToken);
        malformed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadAsync(malformed)).GetProperty("type").GetString().Should().Be("/problems/invalid-declaration");
    }

    [Fact]
    public async Task Former_source_keys_are_stored_and_read_back_and_a_repeated_one_is_refused()
    {
        var type = NewFormType();
        var renamed = await _client.PutAsJsonAsync(
            $"/formtypes/{type}/declaration",
            new { tableName = $"t_{type}", declarationVersion = 1, fields = new[] { new { name = "quantity", type = "integer", formerSourceKeys = (string[])["qty", "/line/qty"], numberAsText = true } } },
            TestContext.Current.CancellationToken);
        renamed.StatusCode.Should().Be(HttpStatusCode.Created, await renamed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var read = await ReadAsync(await _client.GetAsync($"/formtypes/{type}/declaration", TestContext.Current.CancellationToken));
        read.GetProperty("fields")[0].GetProperty("formerSourceKeys").EnumerateArray().Select(k => k.GetString()).Should().Equal("qty", "/line/qty");
        read.GetProperty("fields")[0].GetProperty("numberAsText").GetBoolean().Should().BeTrue();

        var repeated = await _client.PutAsJsonAsync(
            $"/formtypes/{NewFormType()}/declaration",
            new { tableName = "t", declarationVersion = 1, fields = new[] { new { name = "quantity", type = "integer", formerSourceKeys = (string[])["quantity"] } } },
            TestContext.Current.CancellationToken);
        repeated.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadAsync(repeated)).GetProperty("type").GetString().Should().Be("/problems/invalid-declaration");
    }

    [Fact]
    public async Task A_derivation_is_stored_and_read_back_and_one_the_field_type_does_not_fit_is_refused()
    {
        var type = NewFormType();
        var derived = await _client.PutAsJsonAsync(
            $"/formtypes/{type}/declaration",
            new
            {
                tableName = $"t_{type}",
                declarationVersion = 1,
                fields = new[] { new { name = "hour", type = "integer", sourceKey = "time_us", derivation = new { kind = "partOf", part = "hour", epoch = "microseconds" } } },
            },
            TestContext.Current.CancellationToken);
        derived.StatusCode.Should().Be(HttpStatusCode.Created, await derived.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var read = await ReadAsync(await _client.GetAsync($"/formtypes/{type}/declaration", TestContext.Current.CancellationToken));
        var derivation = read.GetProperty("fields")[0].GetProperty("derivation");
        (derivation.GetProperty("kind").GetString(), derivation.GetProperty("part").GetString(), derivation.GetProperty("epoch").GetString())
            .Should().Be(("partOf", "hour", "microseconds"));

        var mismatched = await _client.PutAsJsonAsync(
            $"/formtypes/{NewFormType()}/declaration",
            new
            {
                tableName = "t",
                declarationVersion = 1,
                fields = new[] { new { name = "hour", type = "text", sourceKey = "time_us", derivation = new { kind = "partOf", part = "hour", epoch = "microseconds" } } },
            },
            TestContext.Current.CancellationToken);
        mismatched.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadAsync(mismatched)).GetProperty("type").GetString().Should().Be("/problems/invalid-declaration");

        var malformed = await _client.PutAsJsonAsync(
            $"/formtypes/{NewFormType()}/declaration",
            new
            {
                tableName = "t",
                declarationVersion = 1,
                fields = new[] { new { name = "at", type = "timestamp", sourceKey = "time_us", derivation = new { kind = "fromEpoch" } } },
            },
            TestContext.Current.CancellationToken);
        malformed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private static readonly string[] KindThenTime = ["kind", "time_us"];
    private static readonly string[] Lot = ["lot"];

    [Fact]
    public async Task Indexes_are_stored_and_read_back_and_one_on_an_undeclared_field_is_refused()
    {
        var type = NewFormType();
        var indexed = await _client.PutAsJsonAsync(
            $"/formtypes/{type}/declaration",
            new
            {
                tableName = $"t_{type}",
                declarationVersion = 1,
                fields = new[] { new { name = "kind", type = "text" }, new { name = "time_us", type = "integer" } },
                indexes = new[] { new { fields = KindThenTime } },
            },
            TestContext.Current.CancellationToken);
        indexed.StatusCode.Should().Be(HttpStatusCode.Created, await indexed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var read = await ReadAsync(await _client.GetAsync($"/formtypes/{type}/declaration", TestContext.Current.CancellationToken));
        read.GetProperty("indexes")[0].GetProperty("fields").EnumerateArray().Select(f => f.GetString())
            .Should().Equal("kind", "time_us");

        var plain = NewFormType();
        (await _client.PutAsJsonAsync(
            $"/formtypes/{plain}/declaration",
            new { tableName = $"t_{plain}", declarationVersion = 1, fields = new[] { new { name = "kind", type = "text" } } },
            TestContext.Current.CancellationToken)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await ReadAsync(await _client.GetAsync($"/formtypes/{plain}/declaration", TestContext.Current.CancellationToken)))
            .GetProperty("indexes").GetArrayLength().Should().Be(0);

        var undeclared = await _client.PutAsJsonAsync(
            $"/formtypes/{NewFormType()}/declaration",
            new
            {
                tableName = "t",
                declarationVersion = 1,
                fields = new[] { new { name = "kind", type = "text" } },
                indexes = new[] { new { fields = Lot } },
            },
            TestContext.Current.CancellationToken);
        undeclared.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadAsync(undeclared)).GetProperty("type").GetString().Should().Be("/problems/invalid-declaration");
    }

    [Fact]
    public async Task A_field_declared_twice_is_refused()
    {
        var response = await _client.PutAsJsonAsync(
            $"/formtypes/{NewFormType()}/declaration",
            new
            {
                tableName = "t",
                declarationVersion = 1,
                fields = new[]
                {
                    new { name = "total", type = "integer" },
                    new { name = "Total", type = "text" },
                },
            }, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "one of them would land in the projected column and the other would vanish unreported");
        (await ReadAsync(response)).GetProperty("detail").GetString().Should().Contain("total");
    }

    /// <summary>
    /// The declaration a caller wrote is the one the projection builds from. Without this, every
    /// test above could pass against a surface that accepted declarations and stored none of them.
    /// </summary>
    [Fact]
    public async Task A_declaration_written_here_is_what_the_projection_builds()
    {
        var type = NewFormType();
        await DeclareAsync(type, Declaration(type, version: 1));
        await AcceptAsync(type, """{"total":7}""");

        (await ReadAsync(await _client.PostAsync($"/formtypes/{type}/projection", null, TestContext.Current.CancellationToken)))
            .GetProperty("inserted").GetInt32().Should().Be(1);

        var rows = (await ReadAsync(await _client.GetAsync($"/formtypes/{type}/records", TestContext.Current.CancellationToken)))
            .GetProperty("rows");
        rows[0].GetProperty("fields").GetProperty("total").GetInt64().Should().Be(7);
    }

    private static string NewFormType() => $"decw{Guid.NewGuid():N}"[..16];

    /// <summary>
    /// A declaration into a table of the form type's own: a table belongs to one form type, so tests
    /// that each declare a fresh type must not share one.
    /// </summary>
    /// <summary>
    /// A bound field states which value it carries and, optionally, how the target record is found.
    /// All of it comes back; a column the target does not declare, or half of the lookup pair, is a
    /// fault in this declaration and answers as one.
    /// </summary>
    [Fact]
    public async Task A_bound_targets_lookup_pair_reads_back_and_a_missing_column_is_refused()
    {
        var equipment = NewFormType();
        (await _client.PutAsJsonAsync($"/formtypes/{equipment}/declaration", new
        {
            tableName = $"declared_{equipment}",
            declarationVersion = 1,
            fields = new[] { new { name = "number", type = "text" }, new { name = "name", type = "text" } },
        }, TestContext.Current.CancellationToken)).StatusCode.Should().Be(HttpStatusCode.Created);

        object Inspection(string valueField, string? lookupKey, string? viaField) => new
        {
            tableName = $"declared_{equipment}_inspection",
            declarationVersion = 1,
            fields = new object[]
            {
                new { name = "equipment_number", type = "text" },
                new { name = "equipment_name", type = "text", binding = "snapshot", target = new { formType = equipment, valueField, lookupKey, viaField } },
            },
        };

        var missing = await DeclareAsync(NewFormType(), Inspection("label", null, null));
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await ReadAsync(missing);
        problem.GetProperty("type").GetString().Should().Be("/problems/invalid-declaration");
        problem.GetProperty("detail").GetString().Should().Contain("label");

        var half = await DeclareAsync(NewFormType(), Inspection("name", "number", null));
        half.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadAsync(half)).GetProperty("type").GetString().Should().Be("/problems/invalid-declaration");

        var inspection = NewFormType();
        var stored = await DeclareAsync(inspection, Inspection("name", "number", "equipment_number"));
        stored.StatusCode.Should().Be(HttpStatusCode.Created, await stored.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var target = (await ReadAsync(await _client.GetAsync($"/formtypes/{inspection}/declaration", TestContext.Current.CancellationToken)))
            .GetProperty("fields")[1].GetProperty("target");
        target.GetProperty("valueField").GetString().Should().Be("name");
        target.GetProperty("lookupKey").GetString().Should().Be("number");
        target.GetProperty("viaField").GetString().Should().Be("equipment_number");
    }

    [Fact]
    public async Task A_repeated_section_is_declared_on_the_parent_and_reads_back()
    {
        var parent = NewFormType();
        var section = NewFormType();
        var ct = TestContext.Current.CancellationToken;

        var lines = await DeclareAsync(section, new
        {
            tableName = $"declared_{section}",
            declarationVersion = 1,
            fields = new object[] { new { name = "order_no", type = "text" }, new { name = "product", type = "text" } },
        });
        lines.StatusCode.Should().Be(HttpStatusCode.Created, await lines.Content.ReadAsStringAsync(ct));

        var order = await DeclareAsync(parent, new
        {
            tableName = $"declared_{parent}",
            declarationVersion = 1,
            fields = new object[] { new { name = "order_no", type = "text" } },
            relations = new object[] { new { name = "lines", kind = "child", target = section, keyField = "order_no", sectionField = "lines" } },
        });
        order.StatusCode.Should().Be(HttpStatusCode.Created, await order.Content.ReadAsStringAsync(ct));

        var relation = (await ReadAsync(await _client.GetAsync($"/formtypes/{parent}/declaration", ct)))
            .GetProperty("relations")[0];
        relation.GetProperty("sectionField").GetString().Should().Be("lines");

        // The section's own declaration names where its rows come from; the parent's names nothing.
        var sectionOf = (await ReadAsync(await _client.GetAsync($"/formtypes/{section}/declaration", ct))).GetProperty("sectionOf");
        sectionOf.GetProperty("formType").GetString().Should().Be(parent);
        sectionOf.GetProperty("relation").GetString().Should().Be("lines");
        sectionOf.GetProperty("sectionField").GetString().Should().Be("lines");
        sectionOf.GetProperty("keyField").GetString().Should().Be("order_no");
        var parentRead = await ReadAsync(await _client.GetAsync($"/formtypes/{parent}/declaration", ct));
        (!parentRead.TryGetProperty("sectionOf", out var none) || none.ValueKind == JsonValueKind.Null).Should().BeTrue();
    }

    [Fact]
    public async Task A_section_field_that_is_also_a_column_is_an_invalid_declaration()
    {
        var parent = NewFormType();

        var refused = await DeclareAsync(parent, new
        {
            tableName = $"declared_{parent}",
            declarationVersion = 1,
            fields = new object[] { new { name = "lines", type = "text" } },
            relations = new object[] { new { name = "lines", kind = "child", target = NewFormType(), keyField = "order_no", sectionField = "lines" } },
        });

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadAsync(refused)).GetProperty("type").GetString().Should().Be("/problems/invalid-declaration");
    }

    /// <summary>
    /// The stores name columns ignoring case, so <c>total</c> and <c>TOTAL</c> are one column. The refusal used to name
    /// only the first spelling and not say that case is ignored, which sent a caller looking for a field they had
    /// declared once.
    /// </summary>
    [Fact]
    public async Task Two_field_names_that_differ_only_by_case_are_refused_by_naming_both_and_the_rule()
    {
        var type = NewFormType();

        var refused = await DeclareAsync(type, Declaration(type, version: 1, extraField: "TOTAL"));

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var detail = (await ReadAsync(refused)).GetProperty("detail").GetString();
        detail.Should().Contain("'total'").And.Contain("'TOTAL'",
            "the caller has to see both spellings to find the pair they wrote");
        detail.Should().Contain("ignoring case", "a name that differs only by case is not obviously the same name");
    }

    private static object Declaration(string type, int version, int? expected = null, string? extraField = null, string? tableName = null)
    {
        var fields = new List<object> { new { name = "total", type = "integer", nullable = false } };
        if (extraField is not null)
        {
            fields.Add(new { name = extraField, type = "integer", nullable = true });
        }

        return new
        {
            tableName = tableName ?? $"declared_{type}",
            declarationVersion = version,
            expectedDeclarationVersion = expected,
            fields,
        };
    }

    private Task<HttpResponseMessage> DeclareAsync(string type, object declaration) =>
        _client.PutAsJsonAsync($"/formtypes/{type}/declaration", declaration);

    private async Task AcceptAsync(string type, string body)
    {
        var response = await _client.PostAsync(
            $"/formtypes/{type}/documents",
            new StringContent(body, Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var payload = await response.Content.ReadAsStringAsync();
        payload.Should().NotBeEmpty();
        return JsonElement.Parse(payload);
    }
}
