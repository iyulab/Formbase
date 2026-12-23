using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Formbase.Core.InMemory;
using Formbase.Core.Primitives;
using Formbase.Core.Schema;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Formbase.Host.Tests;

/// <summary>
/// Erasing over HTTP: nobody may unless a key says so, the reply says what is gone and what it could not reach, and the
/// document keeps its place in the stream.
/// </summary>
public sealed class ErasureSurfaceTests : IClassFixture<WebApplicationFactory<Program>>
{
    private static readonly string Access = new('a', 32);
    private static readonly string Erasing = new('e', 32);

    private readonly WebApplicationFactory<Program> _factory;

    public ErasureSurfaceTests(WebApplicationFactory<Program> factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_erased_record_leaves_the_records_and_reads_back_without_its_content()
    {
        using var host = Host(access: Access, erasing: Erasing);
        using var client = Client(host, Erasing);
        host.Services.GetRequiredService<InMemoryFieldHintSource>()
            .Declare(new FormTypeHints(FormTypeRef.Create("people"), "people", [new FieldHint("name", ColumnType.Text)]));
        var id = Guid.NewGuid();
        await SendAsync(client, id, HttpStatusCode.Created);
        (await client.PostAsync("/formtypes/people/projection", null, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await client.PostAsJsonAsync("/formtypes/people/erasures", new { recordKey = "p-1", reason = "asked to" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var erased = await ReadAsync(response);
        erased.GetProperty("documents")[0].GetProperty("documentId").GetGuid().Should().Be(id);
        erased.GetProperty("projectionCleared").GetBoolean().Should().BeTrue();
        erased.GetProperty("unclearedTables").GetArrayLength().Should().Be(0);
        erased.GetProperty("notReached").GetArrayLength().Should().BePositive("«erased» must not be read as more than it is");
        (await ReadAsync(await client.GetAsync("/formtypes/people/records", Ct))).GetProperty("rows").GetArrayLength().Should().Be(0);

        var document = await ReadAsync(await client.GetAsync($"/documents/{id}", Ct));
        document.GetProperty("body").ValueKind.Should().Be(JsonValueKind.Null);
        document.GetProperty("retired").GetBoolean().Should().BeFalse();
        document.GetProperty("recordKey").GetString().Should().Be("p-1");
        document.GetProperty("erased").GetProperty("reason").GetString().Should().Be("asked to");

        var resent = await SendAsync(client, id, HttpStatusCode.Gone);
        resent.GetProperty("type").GetString().Should().Be("/problems/document-erased");
    }

    /// <summary>Writing is not erasing: an access key does not allow it, and neither does a host that asks nobody for a key.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Without_an_erasing_key_nothing_is_erased(bool accessKeyed, bool erasingConfigured)
    {
        using var host = Host(accessKeyed ? Access : null, erasingConfigured ? Erasing : null);
        using var client = Client(host, Access);
        var id = Guid.NewGuid();
        await SendAsync(client, id, HttpStatusCode.Created);

        var response = await client.PostAsJsonAsync("/formtypes/people/erasures", new { documentId = id, reason = "asked to" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ReadAsync(response)).GetProperty("type").GetString().Should().Be("/problems/erasure-not-allowed");
        (await ReadAsync(await client.GetAsync($"/documents/{id}", Ct))).GetProperty("body").ValueKind.Should().Be(JsonValueKind.Object);
    }

    [Theory]
    [InlineData("""{"reason":"asked to"}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"reason":"asked to","recordKey":" "}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"reason":"asked to","recordKey":"a","documentId":"0f0e9a2c-3d4b-4c11-9a1e-6b8d5f2a7c33"}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"reason":" ","recordKey":"a"}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"recordKey":"a"}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"reason":"asked to","recordKey":"nobody"}""", HttpStatusCode.NotFound)]
    public async Task A_request_that_names_nothing_to_erase_is_refused(string body, HttpStatusCode expected)
    {
        using var host = Host(access: null, erasing: Erasing);
        using var client = Client(host, Erasing);

        var response = await client.PostAsync("/formtypes/people/erasures", new StringContent(body, Encoding.UTF8, "application/json"), Ct);

        response.StatusCode.Should().Be(expected);
    }

    private static async Task<JsonElement> SendAsync(HttpClient client, Guid id, HttpStatusCode expected)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/formtypes/people/documents?recordKey=p-1")
        {
            Content = new StringContent("""{"name":"someone"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", id.ToString());
        var response = await client.SendAsync(request, Ct);
        response.StatusCode.Should().Be(expected);
        return await ReadAsync(response);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonElement.Parse(await response.Content.ReadAsStringAsync(Ct));

    private static HttpClient Client(WebApplicationFactory<Program> host, string key)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    private WebApplicationFactory<Program> Host(string? access, string? erasing) =>
        _factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Formbase:Access:Keys:0"] = access, ["Formbase:Access:EraseKeys:0"] = erasing })));
}
