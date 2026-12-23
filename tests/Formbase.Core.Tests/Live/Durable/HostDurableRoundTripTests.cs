using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Formbase.Core.Tests.Live.Durable;

/// <summary>
/// The deployment shape, end to end: the HTTP host over a real PostgreSQL and a real MorphDB.
/// <para>
/// Everything below is covered against the in-process stores already, and that is exactly why this
/// exists — those tests prove the surface is wired to <em>a</em> store, not that it works over the
/// one a deployment runs. The durable path crosses two networks, a schema bootstrap and a projection
/// target that is a separate service, and none of that is exercised by a dictionary.
/// </para>
/// <para>
/// It lives here rather than beside the other host tests because the fixtures that stand up both
/// services are here. Duplicating them in the host's test project is the structure this suite has
/// been burned by twice: two copies of a container setup drift, and the copy that drifts is the one
/// nobody is looking at.
/// </para>
/// Requires Docker (category: Live.Durable).
/// </summary>
[Collection(DurableCollection.Name)]
public sealed class HostDurableRoundTripTests : IAsyncLifetime
{
    private readonly DurableFixture _fixture;
    private static readonly string ErasingKey = new('e', 32);

    private WebApplicationFactory<Program>? _factory;
    private HttpClient _client = null!;

    public HostDurableRoundTripTests(DurableFixture fixture) => _fixture = fixture;

    public ValueTask InitializeAsync()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            // Host settings rather than a configuration source added later: the composition reads
            // configuration while registering services, so a source appended during build arrives
            // after the stores have already been chosen.
            builder.UseSetting("Formbase:Store", "Durable");
            builder.UseSetting("ConnectionStrings:Formbase", _fixture.PostgresConnectionString);
            builder.UseSetting("Formbase:MorphDb:Url", _fixture.MorphDbUrl);
            builder.UseSetting("Formbase:MorphDb:Secret", _fixture.MorphDbSecret);
            builder.UseSetting("Formbase:MorphDb:ProjectId", _fixture.MorphDbProjectId.ToString());
            builder.UseSetting("Formbase:Access:EraseKeys:0", ErasingKey);
        });

        _client = _factory.CreateClient();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }
    }

    [Fact]
    public async Task The_host_reports_itself_as_durable()
    {
        var settings = await ReadAsync(await _client.GetAsync("/settings", TestContext.Current.CancellationToken));

        settings.GetProperty("durable").GetBoolean().Should().BeTrue();
        settings.GetProperty("storeProfile").GetString().Should().Be("durable");
    }

    /// <summary>
    /// One pass through every operation the surface offers, over the stores a deployment runs.
    /// </summary>
    [Fact]
    public async Task A_document_declared_and_projected_reads_back_through_the_surface()
    {
        var type = NewFormType();

        var accepted = await AcceptAsync(type, """{"total":41}""");
        var documentId = accepted.GetProperty("documentId").GetGuid();

        var stored = await ReadAsync(await _client.GetAsync($"/documents/{documentId}", TestContext.Current.CancellationToken));
        stored.GetProperty("body").GetProperty("total").GetInt64().Should().Be(41,
            "the raw store is the source of truth and it is a different database from the projection");

        await DeclareAsync(type);
        var run = await ReadAsync(await _client.PostAsync($"/formtypes/{type}/projection", null, TestContext.Current.CancellationToken));
        run.GetProperty("projected").GetBoolean().Should().BeTrue(
            await _client.GetStringAsync($"/formtypes/{type}/projection", TestContext.Current.CancellationToken));
        run.GetProperty("inserted").GetInt32().Should().Be(1);

        var records = await ReadAsync(await _client.GetAsync($"/formtypes/{type}/records", TestContext.Current.CancellationToken));
        records.GetProperty("rows")[0].GetProperty("fields").GetProperty("total").GetInt64().Should().Be(41,
            "the row came back from MorphDB, having gone in from PostgreSQL");
        var record = records.GetProperty("rows")[0].GetProperty("record");
        record.GetProperty("document").GetGuid().Should().Be(documentId, "the row names the document it was projected from");
        record.GetProperty("key").ValueKind.Should().Be(JsonValueKind.Null, "the document was sent without a record key");
    }

    /// <summary>
    /// What «erased» claims, looked for where the content was: neither the raw table nor the projected one holds it, read
    /// from the databases and not through the engine that says so — and the projection is current without a rebuild.
    /// </summary>
    [Fact]
    public async Task Erased_content_is_in_neither_database()
    {
        var ct = TestContext.Current.CancellationToken;
        var type = NewFormType();
        await DeclareAsync(type);
        var kept = await AcceptAsync(type, """{"total":1}""");
        var erased = await AcceptAsync(type, """{"total":86753}""");
        await _client.PostAsync($"/formtypes/{type}/projection", null, ct);
        (await RawTextAsync()).Should().Contain("86753");

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/formtypes/{type}/erasures")
        {
            Content = JsonContent.Create(new { documentId = erased.GetProperty("documentId").GetGuid(), reason = "asked to" }),
        };
        request.Headers.Authorization = new("Bearer", ErasingKey);
        var reply = await ReadAsync(await _client.SendAsync(request, ct));

        reply.GetProperty("projectionCleared").GetBoolean().Should().BeTrue(reply.GetRawText());
        (await RawTextAsync()).Should().NotContain("86753").And.Contain("asked to");
        var rows = await _fixture.CreateMorphDbClient().Data.QueryAsync(type, cancellationToken: ct);
        rows.Data.Should().ContainSingle();
        JsonSerializer.Serialize(rows.Data).Should().Contain(kept.GetProperty("documentId").GetString()).And.NotContain("86753");
        var status = await ReadAsync(await _client.GetAsync($"/formtypes/{type}/projection", ct));
        status.GetProperty("state").GetString().Should().Be("projected");

        async Task<string> RawTextAsync()
        {
            await using var source = _fixture.CreateIndependentDataSource();
            await using var command = source.CreateCommand("SELECT string_agg(d::text, ' ') FROM formbase.raw_documents d WHERE form_type = $1");
            command.Parameters.AddWithValue(type);
            return (string)(await command.ExecuteScalarAsync(ct))!;
        }
    }

    /// <summary>
    /// The key is the document's identity in a real database with a real unique constraint behind
    /// it, which is a different claim from a dictionary refusing a duplicate key.
    /// </summary>
    [Fact]
    public async Task A_repeated_submission_takes_no_new_position_in_the_real_stream()
    {
        var type = NewFormType();
        var key = Guid.NewGuid();

        await AcceptAsync(type, """{"total":1}""", key);
        var first = (await ReadAsync(await _client.GetAsync($"/documents/{key}", TestContext.Current.CancellationToken)))
            .GetProperty("watermark").GetInt64();

        await AcceptAsync(type, """{"total":1}""", key);
        var second = (await ReadAsync(await _client.GetAsync($"/documents/{key}", TestContext.Current.CancellationToken)))
            .GetProperty("watermark").GetInt64();

        second.Should().Be(first, "a retry is not a new document, so it takes no new position");
    }

    /// <summary>
    /// PostgreSQL gives a body back as <c>jsonb</c> — properties reordered, whitespace gone — so a retry
    /// is recognized by value over the real store, and a different body under the same key is still
    /// refused there.
    /// </summary>
    [Fact]
    public async Task A_retry_matches_the_stored_body_by_value_and_a_different_body_is_refused()
    {
        var type = NewFormType();
        var key = Guid.NewGuid();

        await AcceptAsync(type, """{"zeta":1,"alpha":{"b":2,"a":1}}""", key);
        await AcceptAsync(type, """{ "alpha" : { "a" : 1, "b" : 2 }, "zeta" : 1 }""", key);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/formtypes/{type}/documents")
        {
            Content = new StringContent("""{"zeta":2}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", key.ToString());
        (await _client.SendAsync(request, TestContext.Current.CancellationToken)).StatusCode
            .Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    /// <summary>
    /// The stream read over the real raw store, with another form type's documents interleaved so its
    /// positions are not simply 1..n. A partial declaration and a projection sit in between, and the
    /// fields nothing declared must still come back — that is what a consumer across the container
    /// boundary reads here and nowhere else.
    /// </summary>
    [Fact]
    public async Task A_form_types_stream_pages_over_the_real_raw_store_with_undeclared_fields()
    {
        var type = NewFormType();
        var other = NewFormType();
        for (var n = 1; n <= 3; n++)
        {
            await AcceptAsync(type, $$"""{"total":{{n}},"note":"n{{n}}"}""");
            await AcceptAsync(other, """{"total":0}""");
        }

        await DeclareAsync(type);
        await _client.PostAsync($"/formtypes/{type}/projection", null, TestContext.Current.CancellationToken);

        var notes = new List<string?>();
        long after = 0;
        long head;
        while (true)
        {
            var page = await ReadAsync(await _client.GetAsync(
                $"/formtypes/{type}/documents?after={after}&limit=2", TestContext.Current.CancellationToken));
            head = page.GetProperty("rawHead").GetInt64();
            var documents = page.GetProperty("documents").EnumerateArray().ToList();
            if (documents.Count == 0)
            {
                break;
            }

            documents.Should().OnlyContain(d => d.GetProperty("formType").GetString() == type);
            notes.AddRange(documents.Select(d => d.GetProperty("body").GetProperty("note").GetString()));
            after = documents[^1].GetProperty("watermark").GetInt64();
        }

        notes.Should().Equal(["n1", "n2", "n3"],
            "the undeclared field is in the stream whatever the declaration and projection did");
        after.Should().Be(head);
    }

    /// <summary>
    /// Removing a declaration drops a table in MorphDB and forgets state in PostgreSQL — two
    /// services, one operation. The in-process version of this cannot fail the way the real one can.
    /// </summary>
    [Fact]
    public async Task Removing_a_declaration_drops_the_real_table_and_rebuilds_from_raw()
    {
        var type = NewFormType();
        await AcceptAsync(type, """{"total":7}""");
        await DeclareAsync(type);
        await _client.PostAsync($"/formtypes/{type}/projection", null, TestContext.Current.CancellationToken);

        (await _client.DeleteAsync($"/formtypes/{type}/declaration", TestContext.Current.CancellationToken)).StatusCode
            .Should().Be(HttpStatusCode.NoContent);

        // Asked of MorphDB directly. Nothing the surface answers can see a leftover table: the next
        // projection drops and rebuilds anyway, so an orphan would sit there indefinitely and every
        // response would look correct.
        await using var morphDb = _fixture.CreateMorphDbClient();
        (await morphDb.Schema.GetTableAsync(type, TestContext.Current.CancellationToken)).Should().BeNull(
            "the table went with the declaration — one left behind is storage nothing points at, " +
            "and nothing else would ever mention it");

        await DeclareAsync(type);
        (await _client.GetAsync($"/formtypes/{type}/records", TestContext.Current.CancellationToken)).StatusCode
            .Should().Be(HttpStatusCode.Conflict,
                "the table went with the declaration, so a re-declared form type serves nothing " +
                "until it is projected again");

        await _client.PostAsync($"/formtypes/{type}/projection", null, TestContext.Current.CancellationToken);
        var records = await ReadAsync(await _client.GetAsync($"/formtypes/{type}/records", TestContext.Current.CancellationToken));
        records.GetProperty("rows")[0].GetProperty("fields").GetProperty("total").GetInt64().Should().Be(7,
            "raw was never touched, so the projection is reconstructible");
    }

    /// <summary>
    /// What the durable profile is for. A second host over the same databases sees everything the
    /// first one did — which is the claim the in-process profile cannot make at all.
    /// </summary>
    [Fact]
    public async Task A_second_host_over_the_same_databases_sees_the_same_state()
    {
        var type = NewFormType();
        await AcceptAsync(type, """{"total":5}""");
        await DeclareAsync(type);
        await _client.PostAsync($"/formtypes/{type}/projection", null, TestContext.Current.CancellationToken);

        await using var restarted = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Formbase:Store", "Durable");
            builder.UseSetting("ConnectionStrings:Formbase", _fixture.PostgresConnectionString);
            builder.UseSetting("Formbase:MorphDb:Url", _fixture.MorphDbUrl);
            builder.UseSetting("Formbase:MorphDb:Secret", _fixture.MorphDbSecret);
            builder.UseSetting("Formbase:MorphDb:ProjectId", _fixture.MorphDbProjectId.ToString());
            builder.UseSetting("Formbase:Access:EraseKeys:0", ErasingKey);
        });
        using var client = restarted.CreateClient();

        var status = await ReadAsync(await client.GetAsync($"/formtypes/{type}/projection", TestContext.Current.CancellationToken));
        status.GetProperty("state").GetString().Should().Be("projected",
            "a restarted host that forgot its declarations would read notProjected while both " +
            "databases still held the projection");

        var records = await ReadAsync(await client.GetAsync($"/formtypes/{type}/records", TestContext.Current.CancellationToken));
        records.GetProperty("rows")[0].GetProperty("fields").GetProperty("total").GetInt64().Should().Be(5);
    }

    /// <summary>
    /// A form type whose only record is retired projects to an empty table through the surface — a store that files
    /// one record per thing and retires what is gone reaches this whenever the last thing goes.
    /// </summary>
    [Fact]
    public async Task Retiring_the_only_record_projects_an_empty_table_through_the_surface()
    {
        var ct = TestContext.Current.CancellationToken;
        var type = NewFormType();
        await DeclareAsync(type);
        (await _client.PostAsync($"/formtypes/{type}/documents?recordKey=k1", new StringContent("""{"total":1}""", Encoding.UTF8, "application/json"), ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        await ReadAsync(await _client.PostAsync($"/formtypes/{type}/projection", null, ct));

        await ReadAsync(await _client.DeleteAsync($"/formtypes/{type}/records?recordKey=k1", ct));
        var run = await ReadAsync(await _client.PostAsync($"/formtypes/{type}/projection", null, ct));

        run.GetProperty("inserted").GetInt32().Should().Be(0);
        (await ReadAsync(await _client.GetAsync($"/formtypes/{type}/records", ct))).GetProperty("rows").GetArrayLength().Should().Be(0);
    }

    private static string NewFormType() => $"hostdur{Guid.NewGuid():N}"[..18];

    /// <summary>
    /// The version check only protects anything if the durable store keeps the version it is handed.
    /// It used to read every declaration back as version 1 and drop its relations, so the second
    /// replacement of a form type was refused as a conflict and a declared relation was gone.
    /// </summary>
    [Fact]
    public async Task Replacements_advance_the_stored_version_and_keep_declared_relations()
    {
        var type = $"ver{Guid.NewGuid():N}"[..16];
        object Declaration(int version, int? expected) => new
        {
            tableName = type,
            declarationVersion = version,
            expectedDeclarationVersion = expected,
            fields = new[] { new { name = "total", type = "integer" } },
            relations = new[] { new { name = "lines", kind = "child", target = $"{type}-line", keyField = "parent" } },
        };

        (await _client.PutAsJsonAsync($"/formtypes/{type}/declaration", Declaration(1, null), TestContext.Current.CancellationToken)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await _client.PutAsJsonAsync($"/formtypes/{type}/declaration", Declaration(2, 1), TestContext.Current.CancellationToken)).StatusCode.Should().Be(HttpStatusCode.OK);
        var third = await _client.PutAsJsonAsync($"/formtypes/{type}/declaration", Declaration(3, 2), TestContext.Current.CancellationToken);

        third.StatusCode.Should().Be(HttpStatusCode.OK, await third.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var readBack = await ReadAsync(await _client.GetAsync($"/formtypes/{type}/declaration", TestContext.Current.CancellationToken));
        readBack.GetProperty("declarationVersion").GetInt32().Should().Be(3);
        readBack.GetProperty("relations")[0].GetProperty("target").GetString().Should().Be($"{type}-line");
    }

    /// <summary>
    /// A bound field over the real stores: the declaration names the form type the value comes from,
    /// and the durable declaration store used to read that form type back empty — so this projection
    /// failed before it reached MorphDB, and nothing had ever driven a bound column through the host.
    /// </summary>
    [Fact]
    public async Task A_form_type_with_a_bound_field_projects_through_the_real_stores()
    {
        var ct = TestContext.Current.CancellationToken;
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var equipment = $"eq{suffix}";
        var inspection = $"in{suffix}";

        (await _client.PutAsJsonAsync($"/formtypes/{equipment}/declaration", new
        {
            tableName = equipment,
            declarationVersion = 1,
            fields = new[] { new { name = "code", type = "text" }, new { name = "name", type = "text" } },
        }, ct)).StatusCode.Should().Be(HttpStatusCode.Created);
        var declared = await _client.PutAsJsonAsync($"/formtypes/{inspection}/declaration", new
        {
            tableName = inspection,
            declarationVersion = 1,
            fields = new object[]
            {
                new { name = "equipment", type = "text", binding = "snapshot", target = new { formType = equipment, valueField = "code" } },
                new { name = "result", type = "text", binding = "stored", target = (object?)null },
            },
        }, ct);
        declared.StatusCode.Should().Be(HttpStatusCode.Created, await declared.Content.ReadAsStringAsync(ct));

        await AcceptAsync(equipment, """{"code":"EQ-1","name":"Pump"}""");
        await AcceptAsync(inspection, """{"equipment":"EQ-1","result":"ok"}""");

        var readBack = await ReadAsync(await _client.GetAsync($"/formtypes/{inspection}/declaration", ct));
        readBack.GetProperty("fields")[0].GetProperty("target").GetProperty("formType").GetString().Should().Be(equipment);

        var run = await ReadAsync(await _client.PostAsync($"/formtypes/{inspection}/projection", null, ct));
        run.GetProperty("projected").GetBoolean().Should().BeTrue(await _client.GetStringAsync($"/formtypes/{inspection}/projection", ct));

        var records = await ReadAsync(await _client.GetAsync($"/formtypes/{inspection}/records", ct));
        records.GetProperty("rows")[0].GetProperty("fields").GetProperty("equipment").GetString().Should().Be("EQ-1");
        records.GetProperty("rows")[0].GetProperty("fields").GetProperty("result").GetString().Should().Be("ok");
    }

    /// <summary>
    /// The rest of the declaration vocabulary over the real stores — a renamed field (<c>sourceKey</c>),
    /// a <c>reference</c> field the engine leaves empty and names, and a <c>child</c> relation
    /// MorphDB materializes. The durable declaration store used to drop relations, so the relation never
    /// reached MorphDB through this host; nothing had driven any of these through it.
    /// </summary>
    [Fact]
    public async Task Renamed_fields_reference_fields_and_child_relations_work_through_the_real_stores()
    {
        var ct = TestContext.Current.CancellationToken;
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var notice = $"no{suffix}";
        var lot = $"lo{suffix}";

        (await _client.PutAsJsonAsync($"/formtypes/{lot}/declaration", new
        {
            tableName = lot,
            declarationVersion = 1,
            fields = new[] { new { name = "noticeId", type = "text" }, new { name = "amount", type = "integer" } },
        }, ct)).StatusCode.Should().Be(HttpStatusCode.Created);
        var declared = await _client.PutAsJsonAsync($"/formtypes/{notice}/declaration", new
        {
            tableName = notice,
            declarationVersion = 1,
            fields = new object[]
            {
                new { name = "noticeId", type = "text", sourceKey = (string?)null, binding = "stored", target = (object?)null },
                new { name = "publishedAt", type = "timestamp", sourceKey = "published_at", binding = "stored", target = (object?)null },
                new { name = "buyerName", type = "text", sourceKey = (string?)null, binding = "reference", target = new { formType = lot, valueField = "noticeId" } },
            },
            relations = new[] { new { name = "lots", kind = "child", target = lot, keyField = "noticeId" } },
        }, ct);
        declared.StatusCode.Should().Be(HttpStatusCode.Created, await declared.Content.ReadAsStringAsync(ct));

        await AcceptAsync(lot, """{"noticeId":"N-1","amount":5}""");
        await AcceptAsync(notice, """{"noticeId":"N-1","published_at":"2026-09-30T00:00:00Z","buyerName":"a copy"}""");

        (await ReadAsync(await _client.PostAsync($"/formtypes/{lot}/projection", null, ct)))
            .GetProperty("projected").GetBoolean().Should().BeTrue();
        var run = await ReadAsync(await _client.PostAsync($"/formtypes/{notice}/projection", null, ct));
        run.GetProperty("projected").GetBoolean().Should().BeTrue(await _client.GetStringAsync($"/formtypes/{notice}/projection", ct));
        run.GetProperty("unresolvedReferences").EnumerateArray().Select(e => e.GetString())
            .Should().Contain("buyerName", "a reference column is left empty and named, not filled with the document's copy");

        var row = (await ReadAsync(await _client.GetAsync($"/formtypes/{notice}/records", ct))).GetProperty("rows")[0].GetProperty("fields");
        row.GetProperty("noticeId").GetString().Should().Be("N-1");
        row.GetProperty("publishedAt").ValueKind.Should().NotBe(JsonValueKind.Null, "the renamed field reads its original document key");
        row.TryGetProperty("buyerName", out var buyer).Should().BeTrue();
        buyer.ValueKind.Should().Be(JsonValueKind.Null);

        (await QueryRelationNamesAsync(notice, ct)).Should().Contain("lots",
            "the declared child relation reaches MorphDB only if the declaration store kept it");
    }

    /// <summary>MorphDB's REST schema client reads no relations; GraphQL's <c>table(name).relations</c> does.</summary>
    private async Task<IReadOnlyList<string>> QueryRelationNamesAsync(string tableName, CancellationToken ct)
    {
        using var http = new HttpClient { BaseAddress = new Uri(_fixture.MorphDbUrl) };
        if (_fixture.MorphDbSecret is { } secret)
        {
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", secret);
        }
        http.DefaultRequestHeaders.Add("X-Project-Id", _fixture.MorphDbProjectId.ToString());
        var response = await http.PostAsJsonAsync("/graphql", new
        {
            query = $$"""query { table(name: "{{tableName}}") { relations { name } } }""",
        }, ct);
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var relations = body.RootElement.GetProperty("data").GetProperty("table").GetProperty("relations");
        return relations.ValueKind == JsonValueKind.Array
            ? [.. relations.EnumerateArray().Select(r => r.GetProperty("name").GetString()!)]
            : [];
    }

    private async Task<JsonElement> AcceptAsync(string type, string body, Guid? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/formtypes/{type}/documents")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key.Value.ToString());
        }

        var response = await _client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await ReadAsync(response);
    }

    private async Task DeclareAsync(string type)
    {
        var response = await _client.PutAsJsonAsync($"/formtypes/{type}/declaration", new
        {
            tableName = type,
            declarationVersion = 1,
            fields = new[] { new { name = "total", type = "integer" } },
        });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var payload = await response.Content.ReadAsStringAsync();
        ((int)response.StatusCode).Should().BeLessThan(400, payload);
        return JsonElement.Parse(payload);
    }
}
