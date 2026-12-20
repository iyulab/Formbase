using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Formbase.Core.Ports;
using Formbase.Core.Primitives;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Formbase.Host.Tests;

/// <summary>
/// The operations the surface can promise unconditionally: a document is accepted without a
/// declaration, and it can be read back — by id, or in its form type's stream — whatever the
/// projection is doing.
/// <para>
/// They run against the host as it is built, not against the engine behind it. The engine's
/// idempotency has its own tests; what is untested until here is whether the HTTP surface carries
/// it — a key read from the wrong place, or dropped, leaves the engine correct and the caller
/// duplicating documents on every retry.
/// </para>
/// </summary>
public sealed class DocumentSurfaceTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public DocumentSurfaceTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task A_document_is_accepted_without_any_declaration()
    {
        var response = await PostAsync("orders", """{"customer":"ada","total":42}""");

        response.StatusCode.Should().Be(HttpStatusCode.Created,
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var accepted = await ReadAsync(response);
        accepted.GetProperty("documentId").GetGuid().Should().NotBeEmpty();
        accepted.GetProperty("formType").GetString().Should().Be("orders");
        response.Headers.Location!.ToString().Should()
            .Be($"/documents/{accepted.GetProperty("documentId").GetGuid()}");
    }

    [Fact]
    public async Task An_accepted_document_reads_back_with_its_body_unchanged()
    {
        const string Body = """{"customer":"ada","total":42,"tags":["urgent"],"note":null}""";

        var accepted = await ReadAsync(await PostAsync("orders", Body));
        var id = accepted.GetProperty("documentId").GetGuid();

        var read = await _client.GetAsync($"/documents/{id}", TestContext.Current.CancellationToken);
        read.StatusCode.Should().Be(HttpStatusCode.OK);

        var document = await ReadAsync(read);
        document.GetProperty("documentId").GetGuid().Should().Be(id);
        document.GetProperty("formType").GetString().Should().Be("orders");
        document.GetProperty("watermark").GetInt64().Should().BeGreaterThan(0);
        document.GetProperty("body").GetRawText().Should().Be(Body,
            "the raw store keeps what was sent — a body that comes back reshaped is a different " +
            "document from the one the caller submitted");
    }

    /// <summary>
    /// The retry a caller actually makes: the first response was lost, so the same request goes out
    /// again with the same key. It must land on the same document rather than a second copy — and
    /// the reply must not say which attempt this was, or the caller learns to distinguish them.
    /// </summary>
    [Fact]
    public async Task Re_submitting_with_the_same_key_returns_the_same_document()
    {
        var key = Guid.NewGuid();

        var first = await ReadAsync(await PostAsync("orders", """{"total":1}""", key));
        var second = await ReadAsync(await PostAsync("orders", """{"total":1}""", key));

        second.GetProperty("documentId").GetGuid().Should().Be(first.GetProperty("documentId").GetGuid());

        // The key is the identity, so the document is addressable by it directly — that equality is
        // what makes a retry safe to issue without first asking what the previous attempt produced.
        var stored = await ReadAsync(await _client.GetAsync($"/documents/{key}", TestContext.Current.CancellationToken));
        stored.GetProperty("documentId").GetGuid().Should().Be(key);
        stored.GetProperty("body").GetRawText().Should().Be("""{"total":1}""");
    }

    /// <summary>
    /// The half of idempotency that is easy to lose: the second submission must not consume a
    /// position in the stream. A store that appended a duplicate would still answer with one
    /// document by id, so identity alone does not show it — the watermark does.
    /// </summary>
    [Fact]
    public async Task A_repeated_submission_does_not_advance_the_stream()
    {
        var key = Guid.NewGuid();
        await PostAsync("orders", """{"total":1}""", key);
        var before = (await ReadAsync(await _client.GetAsync($"/documents/{key}", TestContext.Current.CancellationToken)))
            .GetProperty("watermark").GetInt64();

        await PostAsync("orders", """{"total":1}""", key);
        var after = (await ReadAsync(await _client.GetAsync($"/documents/{key}", TestContext.Current.CancellationToken)))
            .GetProperty("watermark").GetInt64();

        after.Should().Be(before, "a retry is not a new document, so it takes no new position");
    }

    /// <summary>
    /// A key sent again under another form type is a second request, not a retry. Answering it as a
    /// retry named the new form type in a 201 while the document stayed under the first one and the new
    /// body went nowhere — so the refusal is checked together with both streams.
    /// </summary>
    [Fact]
    public async Task A_key_reused_for_another_form_type_is_refused_and_stores_nothing()
    {
        var key = Guid.NewGuid();
        var first = UniqueType();
        var second = UniqueType();
        (await PostAsync(first, """{"total":1}""", key)).StatusCode.Should().Be(HttpStatusCode.Created);

        using var reuse = await PostAsync(second, """{"other":"x"}""", key);

        reuse.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await ReadAsync(reuse)).GetProperty("type").GetString().Should().Be("/problems/idempotency-key-reused");
        var held = await ReadAsync(await _client.GetAsync($"/documents/{key}", TestContext.Current.CancellationToken));
        held.GetProperty("formType").GetString().Should().Be(first);
        held.GetProperty("body").GetProperty("total").GetInt32().Should().Be(1);
        var stream = await ReadAsync(await _client.GetAsync($"/formtypes/{second}/documents", TestContext.Current.CancellationToken));
        stream.GetProperty("documents").GetArrayLength().Should().Be(0);
    }

    /// <summary>
    /// The same key and form type with another body is a second request too: answering it as a retry
    /// reported a document that was never stored, and the body sent was dropped.
    /// </summary>
    [Fact]
    public async Task A_key_reused_with_a_different_body_is_refused_and_keeps_the_first()
    {
        var key = Guid.NewGuid();
        var type = UniqueType();
        (await PostAsync(type, """{"total":1}""", key)).StatusCode.Should().Be(HttpStatusCode.Created);

        using var reuse = await PostAsync(type, """{"total":2}""", key);

        reuse.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await ReadAsync(reuse)).GetProperty("type").GetString().Should().Be("/problems/idempotency-key-reused");
        var held = await ReadAsync(await _client.GetAsync($"/documents/{key}", TestContext.Current.CancellationToken));
        held.GetProperty("body").GetProperty("total").GetInt32().Should().Be(1);
    }

    /// <summary>
    /// Two submissions without a key are two documents. Without this, a surface that quietly reused
    /// one identity would pass every test above.
    /// </summary>
    [Fact]
    public async Task Submissions_without_a_key_are_separate_documents()
    {
        var first = await ReadAsync(await PostAsync("orders", """{"total":1}"""));
        var second = await ReadAsync(await PostAsync("orders", """{"total":1}"""));

        second.GetProperty("documentId").GetGuid().Should()
            .NotBe(first.GetProperty("documentId").GetGuid());
    }

    [Fact]
    public async Task A_key_that_cannot_be_an_identity_is_refused()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/formtypes/orders/documents")
        {
            Content = new StringContent("""{"total":1}""", Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Idempotency-Key", "not-a-uuid");

        var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "a key the store cannot use as an identity would stop deduplicating without saying so");
        (await ReadAsync(response)).GetProperty("detail").GetString()
            .Should().Contain("Idempotency-Key");
    }

    [Fact]
    public async Task A_body_that_is_not_json_is_refused()
    {
        var response = await PostAsync("orders", "not json at all");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadAsync(response)).GetProperty("detail").GetString().Should().Contain("JSON");
    }

    [Fact]
    public async Task An_unknown_document_is_a_404_rather_than_an_empty_reply()
    {
        var response = await _client.GetAsync($"/documents/{Guid.NewGuid()}", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadAsync(response)).GetProperty("status").GetInt32().Should().Be(404);
    }

    /// <summary>
    /// The reason the stream read exists: before anything is declared, the documents' fields are
    /// readable over HTTP without knowing any document's id. Records answer only for declared columns
    /// and a single read needs an id the caller received at intake, so without this a consumer on the
    /// other side of the container boundary could not see what has not been declared yet.
    /// </summary>
    [Fact]
    public async Task A_form_types_stream_is_readable_before_anything_is_declared()
    {
        var type = UniqueType();
        await PostAsync(type, """{"wo":"WO-1","started":"2024-03-11"}""");
        await PostAsync(type, """{"wo":"WO-2","tech":"kim"}""");
        await PostAsync(UniqueType(), """{"elsewhere":true}""");

        var page = await ReadAsync(await _client.GetAsync($"/formtypes/{type}/documents", TestContext.Current.CancellationToken));

        var documents = page.GetProperty("documents").EnumerateArray().ToList();
        documents.Select(d => d.GetProperty("body").GetRawText()).Should().Equal(
            """{"wo":"WO-1","started":"2024-03-11"}""",
            """{"wo":"WO-2","tech":"kim"}""");
        documents.Should().OnlyContain(d => d.GetProperty("formType").GetString() == type,
            "a form type's stream carries its own documents and no other type's");
        page.GetProperty("rawHead").GetInt64().Should().Be(documents[^1].GetProperty("watermark").GetInt64(),
            "a page that reached the end of the stream ends at the head it reports");
    }

    /// <summary>
    /// Paging by watermark: each page continues after the last watermark the caller received, the
    /// pages together are the stream in order with nothing repeated or skipped, and a caller that has
    /// read to the head gets an empty page rather than an error.
    /// </summary>
    [Fact]
    public async Task The_stream_pages_by_watermark_until_the_caller_reaches_the_head()
    {
        var type = UniqueType();
        for (var i = 1; i <= 5; i++)
        {
            await PostAsync(type, $$"""{"n":{{i}}}""");
        }

        var seen = new List<string>();
        long after = 0;
        long head;
        while (true)
        {
            var page = await ReadAsync(await _client.GetAsync(
                $"/formtypes/{type}/documents?after={after}&limit=2", TestContext.Current.CancellationToken));
            head = page.GetProperty("rawHead").GetInt64();
            var documents = page.GetProperty("documents").EnumerateArray().ToList();
            documents.Count.Should().BeLessThanOrEqualTo(2);
            if (documents.Count == 0)
            {
                break;
            }

            seen.AddRange(documents.Select(d => d.GetProperty("body").GetRawText()));
            after = documents[^1].GetProperty("watermark").GetInt64();
        }

        seen.Should().Equal("""{"n":1}""", """{"n":2}""", """{"n":3}""", """{"n":4}""", """{"n":5}""");
        after.Should().Be(head, "the caller is caught up exactly when its cursor equals the head");
    }

    [Fact]
    public async Task A_zero_limit_reads_only_the_head()
    {
        var type = UniqueType();
        await PostAsync(type, """{"n":1}""");

        var page = await ReadAsync(await _client.GetAsync(
            $"/formtypes/{type}/documents?limit=0", TestContext.Current.CancellationToken));

        page.GetProperty("documents").GetArrayLength().Should().Be(0);
        page.GetProperty("rawHead").GetInt64().Should().BeGreaterThan(0,
            "the head is what a caller polling for new documents asks for, without paying for a page");
    }

    [Fact]
    public async Task A_form_type_with_no_documents_reads_an_empty_page_at_head_zero()
    {
        var page = await ReadAsync(await _client.GetAsync(
            $"/formtypes/{UniqueType()}/documents", TestContext.Current.CancellationToken));

        page.GetProperty("documents").GetArrayLength().Should().Be(0);
        page.GetProperty("rawHead").GetInt64().Should().Be(0);
    }

    /// <summary>
    /// The durable store keeps only the last of a repeated property and the in-process one keeps both,
    /// so accepting one would make what is read back depend on the deployment.
    /// </summary>
    [Fact]
    public async Task A_document_naming_a_property_twice_is_refused_and_stores_nothing()
    {
        var type = UniqueType();

        using var response = await PostAsync(type, """{"total":1,"total":2}""");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadAsync(response)).GetProperty("type").GetString().Should().Be("/problems/invalid-request");
        var stream = await ReadAsync(await _client.GetAsync($"/formtypes/{type}/documents", TestContext.Current.CancellationToken));
        stream.GetProperty("documents").GetArrayLength().Should().Be(0);
    }

    [Theory]
    [InlineData("limit=-1")]
    [InlineData("limit=1001")]
    [InlineData("after=-1")]
    public async Task A_page_request_that_cannot_be_honoured_is_refused(string query)
    {
        var response = await _client.GetAsync(
            $"/formtypes/{UniqueType()}/documents?{query}", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "a limit clamped to what the server holds would read as the end of the stream");
        (await ReadAsync(response)).GetProperty("type").GetString().Should().Be("/problems/invalid-request");
    }

    /// <summary>
    /// The surface is meant to be described, not only served — an endpoint absent from the document
    /// is invisible to a consumer generating a client from it.
    /// </summary>
    [Fact]
    public async Task The_openapi_document_describes_the_document_operations()
    {
        var response = await _client.GetAsync("/openapi/v1.json", TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var paths = (await ReadAsync(response)).GetProperty("paths");
        paths.TryGetProperty("/formtypes/{type}/documents", out var documents).Should().BeTrue();
        documents.TryGetProperty("post", out _).Should().BeTrue();
        documents.TryGetProperty("get", out _).Should().BeTrue();
        paths.TryGetProperty("/documents/{id}", out _).Should().BeTrue();
    }

    private static string UniqueType() => "stream-" + Guid.NewGuid().ToString("N");

    /// <summary>
    /// A document a durable store cannot hold is the caller's to fix, and the answer says so: a 400 naming where the
    /// character is — not the 503 «intake-failed» a caller retries for good, which is what a store that refuses it
    /// (PostgreSQL's <c>jsonb</c>) used to turn it into.
    /// </summary>
    [Theory]
    [InlineData("""{"lot":"L\u00001"}""", null)]
    [InlineData("""{"l\u0000ot":"L-1"}""", null)]
    [InlineData("""{"lot":"L-1"}""", "a%00b")]
    public async Task A_document_or_record_key_with_a_nul_character_is_a_400_and_nothing_is_stored(string body, string? recordKey)
    {
        var type = $"nul{Guid.NewGuid():N}";
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/formtypes/{type}/documents{(recordKey is null ? "" : $"?recordKey={recordKey}")}")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

        var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var problem = await ReadAsync(response);
        problem.GetProperty("type").GetString().Should().Be("/problems/invalid-document");
        problem.GetProperty("detail").GetString().Should().Contain("U+0000");
        var stream = await ReadAsync(await _client.GetAsync($"/formtypes/{type}/documents", TestContext.Current.CancellationToken));
        stream.GetProperty("documents").GetArrayLength().Should().Be(0);
    }

    /// <summary>
    /// A string or property name with half of a surrogate pair is JSON a parser reads and no store can hold as text
    /// (PostgreSQL's <c>jsonb</c> refuses it). It is the caller's to fix, like U+0000 — not a 500.
    /// </summary>
    [Theory]
    [InlineData("""{"lot":"L\ud800"}""")]
    [InlineData("""{"lot":"\udc00-1"}""")]
    [InlineData("""{"l\ud800ot":"L-1"}""")]
    [InlineData("""{"rows":[{"lot":"x\ud800"}]}""")]
    public async Task A_document_with_an_unpaired_surrogate_is_a_400_and_nothing_is_stored(string body)
    {
        var type = $"sur{Guid.NewGuid():N}";

        var response = await PostAsync(type, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var problem = await ReadAsync(response);
        problem.GetProperty("type").GetString().Should().Be("/problems/invalid-document");
        problem.GetProperty("detail").GetString().Should().Contain("surrogate");
        var stream = await ReadAsync(await _client.GetAsync($"/formtypes/{type}/documents", TestContext.Current.CancellationToken));
        stream.GetProperty("documents").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_document_with_a_whole_surrogate_pair_is_stored()
    {
        var response = await PostAsync($"sur{Guid.NewGuid():N}", """{"lot":"\ud83d\ude00"}""");

        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    /// <summary>
    /// What intake accepts, every read gives back — to a reader with ordinary settings. A document nested as deep
    /// as the parser allows (64) used to be stored and then answer 500 when read, and, read as part of its form
    /// type's stream, made the whole stream answer 500: the response wraps the body a few levels down under the same
    /// limit. Intake now takes half of that, and these reads use the default reader on purpose.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(DocumentBody.MaxIntakeDepth)]
    public async Task A_document_as_deep_as_intake_accepts_reads_back_alone_and_in_its_stream(int depth)
    {
        var type = $"deep{Guid.NewGuid():N}";
        var body = Nested(depth);

        var accepted = await PostAsync(type, body);
        accepted.StatusCode.Should().Be(HttpStatusCode.Created, await accepted.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var id = (await ReadAsync(accepted)).GetProperty("documentId").GetString();

        var single = await _client.GetAsync($"/documents/{id}", TestContext.Current.CancellationToken);
        single.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadAsync(single)).GetProperty("body").GetRawText().Should().Be(body);

        var stream = await _client.GetAsync($"/formtypes/{type}/documents", TestContext.Current.CancellationToken);
        stream.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadAsync(stream)).GetProperty("documents").GetArrayLength().Should().Be(1);
    }

    [Theory]
    [InlineData(DocumentBody.MaxIntakeDepth + 1, "/problems/invalid-document")]
    [InlineData(DocumentBody.MaxDepth, "/problems/invalid-document")]
    [InlineData(DocumentBody.MaxDepth + 1, "/problems/invalid-request")]
    public async Task A_document_nested_deeper_than_intake_accepts_is_a_400_and_nothing_is_stored(int depth, string problemType)
    {
        var type = $"deep{Guid.NewGuid():N}";

        var response = await PostAsync(type, Nested(depth));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        (await ReadAsync(response)).GetProperty("type").GetString().Should().Be(problemType);
        var stream = await ReadAsync(await _client.GetAsync($"/formtypes/{type}/documents", TestContext.Current.CancellationToken));
        stream.GetProperty("documents").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Arrays_count_toward_the_depth_a_document_may_have()
    {
        var tooDeep = """{"a":""" + new string('[', DocumentBody.MaxIntakeDepth) + new string(']', DocumentBody.MaxIntakeDepth) + "}";

        var response = await PostAsync($"deep{Guid.NewGuid():N}", tooDeep);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadAsync(response)).GetProperty("detail").GetString().Should().Contain("nested deeper");
    }

    /// <summary>
    /// A store may hold documents accepted before intake had its own limit — as deep as the parser reads. They are
    /// history and must come back: one of them used to make every page of its stream answer 500.
    /// </summary>
    [Fact]
    public async Task A_document_stored_before_the_intake_limit_still_reads_back_alone_and_in_its_stream()
    {
        var type = $"deep{Guid.NewGuid():N}";
        var body = Nested(DocumentBody.MaxDepth);
        var id = DocumentId.New();
        await _factory.Services.GetRequiredService<IRawStore>().AppendAsync(
            FormTypeRef.Create(type), id, DocumentBody.Parse(body), cancellationToken: TestContext.Current.CancellationToken);

        var single = await _client.GetAsync($"/documents/{id.Value}", TestContext.Current.CancellationToken);
        var stream = await _client.GetAsync($"/formtypes/{type}/documents", TestContext.Current.CancellationToken);

        single.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadDeepAsync(single)).GetProperty("body").GetRawText().Should().Be(body);
        stream.StatusCode.Should().Be(HttpStatusCode.OK, "one stored document must not make its form type's stream unreadable");
        (await ReadDeepAsync(stream)).GetProperty("documents").GetArrayLength().Should().Be(1);
    }

    private static string Nested(int depth) => string.Concat(Enumerable.Repeat("""{"a":""", depth - 1)) + """{"a":1}""" + new string('}', depth - 1);

    // A reader's own depth limit is the reader's: the default (64) is below what a page holding a body 64 deep needs.
    private static async Task<JsonElement> ReadDeepAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = DocumentBody.MaxDepth + 16 });
        return document.RootElement.Clone();
    }

    [Fact]
    public async Task Retiring_a_record_whose_key_has_a_nul_character_is_a_400()
    {
        var response = await _client.DeleteAsync($"/formtypes/nul{Guid.NewGuid():N}/records?recordKey=a%00b", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        (await ReadAsync(response)).GetProperty("type").GetString().Should().Be("/problems/invalid-document");
    }

    private Task<HttpResponseMessage> PostAsync(string type, string body, Guid? idempotencyKey = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/formtypes/{type}/documents")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey.Value.ToString());
        }

        return _client.SendAsync(request);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>());
}
