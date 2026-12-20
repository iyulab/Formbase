using System.Net;
using System.Text;
using Formbase.Core.Errors;
using Formbase.Core.Projection;
using Formbase.MorphDb;
using MorphDB.Client;

namespace Formbase.Core.Tests.MorphDb;

/// <summary>
/// MorphDB inserts a chunk all or none and refuses it with a 400 naming the refused row by its position
/// in the chunk. The store names that row by what a Formbase operator can look up: its document and record key — and it is a
/// refusal of that row, not an outage: the store answered, so retrying changes nothing.
/// </summary>
public class MorphDbBulkInsertRefusalTests
{
    [Fact]
    public async Task A_refused_row_is_named_by_its_document_and_record_key()
    {
        using var http = new HttpClient(new Stub()) { BaseAddress = new Uri("http://morphdb.test") };
        await using var client = new MorphDBClient(http);
        var store = new MorphDbProjectionStore(client);
        var rows = new[]
        {
            Row("doc-a", "rec-a"),
            Row("doc-b", "rec-b"),
        };

        var act = () => store.BulkInsertAsync("invoices", rows, TestContext.Current.CancellationToken);

        var refused = (await act.Should().ThrowAsync<ProjectionRowRefusedException>()).Which;
        refused.Message.Should().Contain("'doc-b'").And.Contain("'rec-b'").And.Contain("'invoices'").And.Contain("[1].amount");
        (refused.Document, refused.RecordKey, refused.Table).Should().Be(("doc-b", "rec-b", "invoices"));
        refused.Reason.Should().Contain("[1].amount");
        refused.InnerException.Should().BeOfType<MorphDBValidationException>();
    }

    /// <summary>
    /// MorphDB refuses a body over its size limit whole. Rows are therefore sent in chunks bounded by what
    /// they hold as well as by how many they are: 500 rows of long text are not one request.
    /// </summary>
    [Fact]
    public async Task Rows_of_long_values_are_sent_in_requests_well_under_the_servers_body_limit()
    {
        var stub = new Stub(accept: true);
        using var http = new HttpClient(stub) { BaseAddress = new Uri("http://morphdb.test") };
        await using var client = new MorphDBClient(http);
        var store = new MorphDbProjectionStore(client);
        var text = new string('x', 1_000_000);
        var rows = Enumerable.Range(0, 40).Select(i => new Dictionary<string, object?>
        {
            [ProjectionSystemColumns.DocumentId] = $"doc-{i}",
            [ProjectionSystemColumns.RecordKey] = null,
            ["amount"] = text,
        }).ToList();

        await store.BulkInsertAsync("invoices", rows, TestContext.Current.CancellationToken);

        stub.Bodies.Should().HaveCountGreaterThan(1, "forty megabytes of values do not fit one request");
        stub.Bodies.Should().OnlyContain(size => size < 10_000_000, "the server refuses a body over 30,000,000 bytes, and escapes can make a value several times its size");
        stub.Rows.Should().Be(40, "every row is sent, once");
    }

    private static Dictionary<string, object?> Row(string document, string record) => new()
    {
        [ProjectionSystemColumns.DocumentId] = document,
        [ProjectionSystemColumns.RecordKey] = record,
        ["amount"] = "x",
    };

    private sealed class Stub(bool accept = false) : HttpMessageHandler
    {
        /// <summary>The size of each insert body received, in the order received.</summary>
        public List<long> Bodies { get; } = [];

        /// <summary>How many rows the insert bodies held together.</summary>
        public int Rows { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Get && accept)
            {
                var sent = await request.Content!.ReadAsStringAsync(cancellationToken);
                Bodies.Add(Encoding.UTF8.GetByteCount(sent));
                var rows = sent.Split("\"fb_doc_id\"").Length - 1;
                Rows += rows;
                return Json(HttpStatusCode.OK, $$"""{"successCount":{{rows}},"failureCount":0,"results":[]}""");
            }

            var (status, body) = request.Method == HttpMethod.Get
                ? (HttpStatusCode.OK, """{"name":"invoices","columns":[]}""")
                : (HttpStatusCode.BadRequest, """{"error":"ValidationError","code":"VALIDATION_ERROR","message":"Validation error for '[1].amount': a value cannot be read as its column's type","details":{"[1].amount":["a value cannot be read as its column's type"]}}""");
            return Json(status, body);
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
