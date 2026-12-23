using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Formbase.Core;
using Formbase.Core.Errors;
using Formbase.Core.InMemory;
using Formbase.Core.Ports;
using Formbase.Core.Primitives;
using Formbase.Core.Projection;
using Formbase.Core.Query;
using Formbase.Core.Schema;
using Formbase.Host.Composition;
using Formbase.Host.Namespaces;
using Formbase.SchemaIntelligence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Formbase.Host.Tests;

/// <summary>
/// The error table in <c>docs/API.md</c> tells a caller to branch on <c>type</c>, which makes each
/// row a promise that some request produces exactly that value with exactly that status. The other
/// documentation gates check the shape of what is written down — routes against routes, the served
/// document against a snapshot — and none of them asks whether the server does what the writing
/// says. A row nothing provokes reads the same as a row something does.
/// <para>
/// So the cases below run the request and read the reply. Which rows have to be covered is not a
/// list kept here: it is parsed from the table itself, so documenting a new problem type fails this
/// suite until a request that provokes it exists. A list would have gone stale in the direction that
/// hides the gap — five of these twelve were undocumented by any test when this was written, and a
/// hand-maintained list is exactly what let that happen quietly.
/// </para>
/// </summary>
public sealed partial class ProblemTypeRoundTripTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public ProblemTypeRoundTripTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    /// <summary>
    /// The rows of the error table, read from the document at test time. The status travels with the
    /// type because half of what the table promises is the status: a caller told to retry a 503 and
    /// to fix their request on a 400 acts differently, so a type answered with the wrong status is
    /// still a broken promise.
    /// </summary>
    public static TheoryData<int, string> DocumentedProblems()
    {
        var data = new TheoryData<int, string>();
        foreach (var (status, type) in ErrorTable())
        {
            data.Add(status, type);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(DocumentedProblems))]
    public async Task Every_documented_problem_type_is_produced_by_a_request_that_provokes_it(
        int status,
        string type)
    {
        Provokers.Should().ContainKey(type,
            "the error table tells callers to branch on this value, and a row no request produces " +
            "is a promise nobody is keeping — add the case that provokes it, or stop documenting it");

        using var response = await Provokers[type](this);
        var payload = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        ((int)response.StatusCode).Should().Be(status, payload);
        JsonElement.Parse(payload).GetProperty("type").GetString()
            .Should().Be(type, payload);
    }

    /// <summary>
    /// The store refusing a row of a document is the same problem type as the store refusing a name, and says which document: a
    /// caller told «unavailable» retries something that will never succeed, and one told nothing of the document cannot find it.
    /// </summary>
    [Fact]
    public async Task A_row_the_store_refuses_is_a_409_projection_refused_that_names_the_document()
    {
        using var factory = WithStore<IProjectionStore>(new FailingRunProjectionStore(
            new InMemoryProjectionStore(),
            new ProjectionRowRefusedException("0b7c1e2a-0000-4000-8000-000000000001", "order-9", "t_orders", "[0].lot: null is not allowed.")));
        using var client = factory.CreateClient();

        using var response = await RunProjectionOfNewTypeAsync(factory, client);
        var payload = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        ((int)response.StatusCode).Should().Be(409, payload);
        var problem = JsonElement.Parse(payload);
        problem.GetProperty("type").GetString().Should().Be("/problems/projection-refused");
        problem.GetProperty("detail").GetString().Should().Contain("0b7c1e2a-0000-4000-8000-000000000001").And.Contain("order-9").And.Contain("null is not allowed");
    }

    /// <summary>
    /// One row, two conditions: the table says <c>invalid-request</c> covers a body that is not JSON
    /// <em>or</em> an idempotency key that is not a UUID. The theory above provokes one of them, and
    /// a case that fixes one condition while naming the row is how a gate ends up looking wider than
    /// it is — the same shape as a test whose name claims a rule and whose body pins one example.
    /// </summary>
    [Fact]
    public async Task A_body_that_is_not_json_is_the_other_half_of_the_same_row()
    {
        using var response = await _client.PostAsync(
            $"/formtypes/{NewFormType()}/documents",
            new StringContent("this is not json", Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        var payload = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        ((int)response.StatusCode).Should().Be(400, payload);
        JsonElement.Parse(payload).GetProperty("type").GetString()
            .Should().Be("/problems/invalid-request", payload);
    }

    /// <summary>
    /// The prose names problem types too, and a reader who meets one there and not in the table has
    /// no status to expect and no row to branch on. This keeps the table the whole list rather than
    /// the part someone remembered to tabulate.
    /// </summary>
    [Fact]
    public void The_table_is_the_whole_list_of_problem_types_the_document_names()
    {
        var document = RepoFile.Read("docs/API.md");

        var mentioned = ProblemTypePattern().Matches(document)
            .Select(m => m.Value)
            .ToHashSet(StringComparer.Ordinal);
        var tabulated = ErrorTable().Select(row => row.Type).ToHashSet(StringComparer.Ordinal);

        mentioned.Should().BeSubsetOf(tabulated,
            "a type the prose names but the table omits leaves the caller without the status it " +
            "arrives with");
        tabulated.Should().NotBeEmpty("the table is what this suite reads its coverage from");
    }

    /// <summary>
    /// One request per row. Everything a case needs it builds itself, because three of them need a
    /// store that fails and a shared one cannot be both broken and working.
    /// </summary>
    private static readonly Dictionary<string, Func<ProblemTypeRoundTripTests, Task<HttpResponseMessage>>> Provokers =
        new(StringComparer.Ordinal)
        {
            ["/problems/invalid-form-type"] = t => t.PostDocumentAsync("%20", """{"total":1}"""),

            ["/problems/invalid-request"] = t =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, $"/formtypes/{NewFormType()}/documents")
                {
                    Content = new StringContent("""{"total":1}""", Encoding.UTF8, "application/json")
                };
                request.Headers.Add("Idempotency-Key", "not-a-uuid");
                return t._client.SendAsync(request);
            },

            ["/problems/invalid-document"] = t => t.PostDocumentAsync(NewFormType(), """{"note":"a\u0000b"}"""),

            ["/problems/invalid-query"] = async t =>
            {
                var type = await t.SeedProjectedAsync();
                return await t._client.GetAsync($"/formtypes/{type}/records?filter=total");
            },

            ["/problems/invalid-declaration"] = t => t._client.PutAsJsonAsync(
                $"/formtypes/{NewFormType()}/declaration",
                new { tableName = "declared", declarationVersion = 1, fields = Array.Empty<object>() }),

            ["/problems/access-key-required"] = async t =>
            {
                using var keyed = t._factory.WithWebHostBuilder(builder =>
                    builder.ConfigureAppConfiguration((_, config) =>
                        config.AddInMemoryCollection(new Dictionary<string, string?>
                        {
                            ["Formbase:Access:Keys:0"] = new string('k', 32),
                        })));
                using var client = keyed.CreateClient();

                return await client.GetAsync($"/documents/{Guid.NewGuid()}");
            },

            ["/problems/erasure-not-allowed"] = t => t._client.PostAsync(
                $"/formtypes/{NewFormType()}/erasures",
                new StringContent("""{"recordKey":"a","reason":"asked to"}""", Encoding.UTF8, "application/json")),

            ["/problems/document-erased"] = async t =>
            {
                var type = NewFormType();
                var id = Guid.NewGuid();
                (await t.PostDocumentAsync(type, """{"total":1}""", id.ToString())).Dispose();
                await t._factory.Services.GetRequiredService<FormbaseEngine>().EraseAsync(FormTypeRef.Create(type), ErasureTarget.Of(DocumentId.From(id)), "asked to");
                return await t.PostDocumentAsync(type, """{"total":1}""", id.ToString());
            },

            ["/problems/no-such-document"] = t => t._client.GetAsync($"/documents/{Guid.NewGuid()}"),

            ["/problems/no-declaration"] = t => t._client.GetAsync($"/formtypes/{NewFormType()}/declaration"),

            ["/problems/no-such-declaration"] = t => t._client.GetAsync($"/formtypes/{NewFormType()}/declaration?seq=1"),

            ["/problems/declaration-history-unsupported"] = async t =>
            {
                // A declaration source written before the history existed: it reads declarations and keeps no past ones.
                using var factory = t.WithStore<IFieldHintSource>(new HintSourceWithoutHistory());
                using var client = factory.CreateClient();

                return await client.GetAsync($"/formtypes/{NewFormType()}/declaration/history");
            },

            ["/problems/unknown-namespace"] = t =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, $"/formtypes/{NewFormType()}/documents")
                {
                    Content = new StringContent("""{"total":1}""", Encoding.UTF8, "application/json")
                };
                request.Headers.Add("Formbase-Namespace", "a-host-that-is-not-this-one");
                return t._client.SendAsync(request);
            },

            ["/problems/not-projected"] = async t =>
            {
                var type = NewFormType();
                (await t.PostDocumentAsync(type, """{"total":1}""")).Dispose();
                return await t._client.GetAsync($"/formtypes/{type}/records");
            },

            ["/problems/projection-unverified"] = async t =>
            {
                var type = await t.SeedProjectedAsync();

                // What the projector does when a failed rebuild's clear also fails: the stamp stays,
                // so it may now describe a half-built table as fresh. Reaching for the port directly
                // reproduces that state without needing a store that fails twice in the right order.
                await t._factory.Services.GetRequiredService<IProjectionState>()
                    .MarkUnverifiedAsync(FormTypeRef.Create(type));

                return await t._client.GetAsync($"/formtypes/{type}/records");
            },

            ["/problems/declaration-version-conflict"] = async t =>
            {
                var type = NewFormType();
                (await t.DeclareAsync(type, version: 1)).Dispose();
                return await t.DeclareAsync(type, version: 2, expected: 99);
            },

            ["/problems/table-name-in-use"] = async t =>
            {
                var table = $"held_{NewFormType()}";
                (await t._client.PutAsJsonAsync(
                    $"/formtypes/{NewFormType()}/declaration",
                    new { tableName = table, declarationVersion = 1, fields = new[] { new { name = "total", type = "integer" } } })).Dispose();
                return await t._client.PutAsJsonAsync(
                    $"/formtypes/{NewFormType()}/declaration",
                    new { tableName = table, declarationVersion = 1, fields = new[] { new { name = "total", type = "integer" } } });
            },

            ["/problems/not-a-section"] = t => t._client.GetAsync($"/formtypes/{NewFormType()}/rows"),

            ["/problems/form-type-is-a-section"] = async t =>
            {
                var parent = NewFormType();
                var section = NewFormType();
                (await t._client.PutAsJsonAsync(
                    $"/formtypes/{section}/declaration",
                    new { tableName = $"t_{section}", declarationVersion = 1, fields = new[] { new { name = "orderNo", type = "text" } } })).Dispose();
                (await t._client.PutAsJsonAsync(
                    $"/formtypes/{parent}/declaration",
                    new
                    {
                        tableName = $"t_{parent}",
                        declarationVersion = 1,
                        fields = new[] { new { name = "orderNo", type = "text" } },
                        relations = new[] { new { name = "lines", kind = "child", target = section, keyField = "orderNo", sectionField = "lines" } },
                    })).Dispose();
                return await t.PostDocumentAsync(section, """{"orderNo":"A-1"}""");
            },

            ["/problems/idempotency-key-reused"] = async t =>
            {
                var key = Guid.NewGuid().ToString();
                (await t.PostDocumentAsync(NewFormType(), """{"total":1}""", key)).Dispose();
                return await t.PostDocumentAsync(NewFormType(), """{"total":1}""", key);
            },

            ["/problems/intake-failed"] = async t =>
            {
                using var factory = t.WithStore<IRawStore>(new UnreachableRawStore());
                using var client = factory.CreateClient();

                return await client.PostAsync(
                    $"/formtypes/{NewFormType()}/documents",
                    new StringContent("""{"total":1}""", Encoding.UTF8, "application/json"));
            },

            ["/problems/projection-table-owned-elsewhere"] = async t =>
            {
                // The store reports the table as another writer's the moment the rebuild asks to
                // drop it — what the MorphDB store does when the table's mark names another owner.
                using var factory = t.WithStore<IProjectionStore>(
                    new ForeignTableProjectionStore(new InMemoryProjectionStore()));
                using var client = factory.CreateClient();

                return await RunProjectionOfNewTypeAsync(factory, client);
            },

            ["/problems/projection-refused"] = async t =>
            {
                // What the MorphDB store raises when MorphDB answers 400 to the table the declaration
                // describes (a reserved or invalid name) — the store is up, so this is not an outage.
                using var factory = t.WithStore<IProjectionStore>(new FailingRunProjectionStore(
                    new InMemoryProjectionStore(),
                    new ProjectionRefusedException("Column name '_id' is reserved.")));
                using var client = factory.CreateClient();
                return await RunProjectionOfNewTypeAsync(factory, client);
            },

            ["/problems/projection-store-missing"] = async t =>
            {
                // What the MorphDB store raises once its project answers PROJECT_NOT_FOUND.
                using var factory = t.WithStore<IProjectionStore>(new FailingRunProjectionStore(
                    new InMemoryProjectionStore(),
                    new ProjectionStoreMissingException("The MorphDB project this host projects into no longer exists.")));
                using var client = factory.CreateClient();
                return await RunProjectionOfNewTypeAsync(factory, client);
            },

            ["/problems/projection-unavailable"] = async t =>
            {
                // Everything but the read succeeds, so the projection is genuinely there and only
                // the query path is down — which is the whole difference between this and the two
                // 409s. A store that failed earlier would never get a projection built to query.
                using var factory = t.WithStore<IProjectionStore>(
                    new UnreadableProjectionStore(new InMemoryProjectionStore()));
                using var client = factory.CreateClient();

                var type = await SeedProjectedAsync(factory, client);
                return await client.GetAsync($"/formtypes/{type}/records");
            },

            ["/problems/schema-proposal-invalid"] = async t =>
            {
                using var factory = t.WithStore<ISchemaProposer>(new ThrowingSchemaProposer(
                    new SchemaProposalFormatException("The proposal is not valid JSON.")));
                using var client = factory.CreateClient();

                return await client.PostAsync($"/formtypes/{NewFormType()}/projection", null);
            },

            ["/problems/schema-proposer-unavailable"] = async t =>
            {
                using var factory = t.WithStore<ISchemaProposer>(new ThrowingSchemaProposer(
                    new SchemaProposerUnavailableException(FormTypeRef.Create(NewFormType()))));
                using var client = factory.CreateClient();

                return await client.PostAsync($"/formtypes/{NewFormType()}/projection", null);
            },

            ["/problems/store-unavailable"] = async t =>
            {
                // The database went away after the host started: a read of the declaration store fails with the
                // driver's own transient error, which no Formbase exception wraps.
                using var factory = t.WithStore<IFieldHintSource>(new UnreachableFieldHintSource());
                using var client = factory.CreateClient();

                return await client.GetAsync($"/formtypes/{NewFormType()}/declaration");
            },

            ["/problems/namespace-unverified"] = async t =>
            {
                // A durable host whose database did not answer: the binding it must confirm before
                // serving anything cannot be read. Nothing listens on port 1, so the refusal is the
                // connection's, not a timeout's.
                using var factory = t._factory.WithWebHostBuilder(builder =>
                    builder.ConfigureTestServices(services =>
                    {
                        services.RemoveAll<StoreProfileSelection>();
                        services.AddSingleton(new StoreProfileSelection(
                            StoreProfile.Durable, new DurableStoreLocation("formbase", Guid.NewGuid())));
                        services.AddSingleton(NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Timeout=1"));
                        services.AddSingleton<NamespaceBinding>();
                    }));
                using var client = factory.CreateClient();

                return await client.GetAsync($"/documents/{Guid.NewGuid()}");
            },
        };

    private static IEnumerable<(int Status, string Type)> ErrorTable()
    {
        foreach (Match row in ErrorRowPattern().Matches(RepoFile.Read("docs/API.md")))
        {
            yield return (int.Parse(row.Groups["status"].Value, CultureInfo.InvariantCulture),
                row.Groups["type"].Value);
        }
    }

    [GeneratedRegex(@"^\|\s*(?<status>\d{3})\s*\|\s*`(?<type>/problems/[a-z-]+)`", RegexOptions.Multiline)]
    private static partial Regex ErrorRowPattern();

    [GeneratedRegex(@"/problems/[a-z-]+")]
    private static partial Regex ProblemTypePattern();

    private static string NewFormType() => $"pt{Guid.NewGuid():N}"[..16];

    private Task<HttpResponseMessage> PostDocumentAsync(string type, string body, string? idempotencyKey = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/formtypes/{type}/documents")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        return _client.SendAsync(request);
    }

    private Task<HttpResponseMessage> DeclareAsync(string type, int version, int? expected = null) =>
        _client.PutAsJsonAsync($"/formtypes/{type}/declaration", new
        {
            tableName = "declared",
            declarationVersion = version,
            expectedDeclarationVersion = expected,
            fields = new[] { new { name = "total", type = "integer", nullable = false } },
        });

    private Task<string> SeedProjectedAsync() => SeedProjectedAsync(_factory, _client);

    private static async Task<string> SeedProjectedAsync(WebApplicationFactory<Program> factory, HttpClient client)
    {
        var type = NewFormType();
        factory.Services.GetRequiredService<InMemoryFieldHintSource>()
            .Declare(new FormTypeHints(FormTypeRef.Create(type), type, [new FieldHint("total", ColumnType.Integer)]));

        using var accepted = await client.PostAsync(
            $"/formtypes/{type}/documents",
            new StringContent("""{"total":1}""", Encoding.UTF8, "application/json"));
        accepted.IsSuccessStatusCode.Should().BeTrue(await accepted.Content.ReadAsStringAsync());

        using var projected = await client.PostAsync($"/formtypes/{type}/projection", null);
        projected.IsSuccessStatusCode.Should().BeTrue(await projected.Content.ReadAsStringAsync());

        return type;
    }

    private WebApplicationFactory<Program> WithStore<TStore>(TStore replacement)
        where TStore : class =>
        _factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TStore>();
                services.AddSingleton(replacement);
            }));

    /// <summary>A raw store that is simply not there — the outage intake has to answer for.</summary>
    /// <summary>A declaration source that reads declarations and implements no history port.</summary>
    private sealed class HintSourceWithoutHistory : IFieldHintSource
    {
        private readonly InMemoryFieldHintSource _inner = new();

        public Task<FormTypeHints?> GetHintsAsync(FormTypeRef type, CancellationToken cancellationToken = default) =>
            _inner.GetHintsAsync(type, cancellationToken);

        public Task<SectionSource?> GetSectionSourceAsync(FormTypeRef section, CancellationToken cancellationToken = default) =>
            _inner.GetSectionSourceAsync(section, cancellationToken);
    }

    private sealed class UnreachableRawStore : IRawStore
    {
        public Task<IReadOnlyList<StoredDocument>> EraseAsync(FormTypeRef type, ErasureTarget target, string reason, CancellationToken cancellationToken = default) =>
            throw Unreachable();

        private static InvalidOperationException Unreachable() =>
            new("The raw store is not reachable.");

        public Task<StoredDocument> AppendAsync(FormTypeRef type, DocumentId id, DocumentBody body, RecordKey? key = null, CancellationToken cancellationToken = default) =>
            throw Unreachable();

        public Task<StoredDocument> RetireAsync(FormTypeRef type, DocumentId id, RecordKey key, CancellationToken cancellationToken = default) =>
            throw Unreachable();

        public Task<StoredDocument> AppendAsync(FormTypeRef type, RawAppend append, CancellationToken cancellationToken = default) =>
            throw Unreachable();

        public Task<IReadOnlyList<StoredDocument>> AppendManyAsync(FormTypeRef type, IReadOnlyList<RawAppend> appends, CancellationToken cancellationToken = default) =>
            throw Unreachable();

        public Task<StoredDocument?> GetAsync(DocumentId id, CancellationToken cancellationToken = default) =>
            throw Unreachable();

        public IAsyncEnumerable<StoredDocument> StreamAsync(FormTypeRef type, Watermark after, CancellationToken cancellationToken = default) =>
            throw Unreachable();

        public Task<Watermark> HeadAsync(FormTypeRef type, CancellationToken cancellationToken = default) =>
            throw Unreachable();
    }

    /// <summary>
    /// Writes land, reads do not. The projection is built and recorded; the store goes away
    /// afterwards, which is the only arrangement that separates "unavailable" from "never built".
    /// </summary>
    private sealed class UnreadableProjectionStore(IProjectionStore inner) : IProjectionStore
    {
        public Task<bool> TableExistsAsync(string tableName, CancellationToken cancellationToken = default) =>
            inner.TableExistsAsync(tableName, cancellationToken);

        public Task DropTableAsync(string tableName, CancellationToken cancellationToken = default) =>
            inner.DropTableAsync(tableName, cancellationToken);

        public Task CreateTableAsync(TableSchema schema, CancellationToken cancellationToken = default) =>
            inner.CreateTableAsync(schema, cancellationToken);

        public Task ShapeTableAsync(TableSchema schema, CancellationToken cancellationToken = default) =>
            inner.ShapeTableAsync(schema, cancellationToken);

        public Task<int> BulkInsertAsync(string tableName, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken = default) =>
            inner.BulkInsertAsync(tableName, rows, cancellationToken);

        public Task<int> ReplaceRowsAsync(string tableName, IReadOnlyCollection<RecordKey> removeKeys, IReadOnlyCollection<DocumentId> removeDocuments, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken = default)
            => inner.ReplaceRowsAsync(tableName, removeKeys, removeDocuments, rows, cancellationToken);

        public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryAsync(string tableName, QuerySpec spec, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The projection store is not reachable.");

        // A rebuild counts the rows it leaves, and the projection has to be there before the query fails.
        public Task<IReadOnlyList<AggregateGroup>> AggregateAsync(string tableName, AggregateSpec spec, CancellationToken cancellationToken = default) =>
            inner.AggregateAsync(tableName, spec, cancellationToken);
    }

    /// <summary>
    /// A projection run against a store that fails mid-run with something that is not a Formbase
    /// error — a connection refused — is the outage the query path reports as 503, not a 500.
    /// </summary>
    [Fact]
    public async Task A_projection_run_against_an_unreachable_store_answers_projection_unavailable()
    {
        using var factory = WithStore<IProjectionStore>(new FailingRunProjectionStore(
            new InMemoryProjectionStore(), new HttpRequestException("Connection refused")));
        using var client = factory.CreateClient();

        using var response = await RunProjectionOfNewTypeAsync(factory, client);

        ((int)response.StatusCode).Should().Be(503);
        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
            .Should().Contain("/problems/projection-unavailable");
    }

    /// <summary>
    /// A 5xx is the host's failure, so its cause reaches the log with the exception — the framework does not log an
    /// exception a handler took, and the problem body names the store, not what went wrong with it.
    /// </summary>
    [Fact]
    public async Task A_projection_answered_503_logs_its_cause()
    {
        var logged = new RecordingLoggerProvider();
        using var factory = WithStore<IProjectionStore>(new FailingRunProjectionStore(
            new InMemoryProjectionStore(), new HttpRequestException("Connection refused")))
            .WithWebHostBuilder(builder => builder.ConfigureLogging(logging => logging.AddProvider(logged)));
        using var client = factory.CreateClient();

        using var response = await RunProjectionOfNewTypeAsync(factory, client);

        ((int)response.StatusCode).Should().Be(503);
        var entry = logged.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && e.Category.EndsWith("FormbaseProblemHandler", StringComparison.Ordinal)).Which;
        entry.Exception!.InnerException.Should().BeOfType<HttpRequestException>().Which.Message.Should().Be("Connection refused");
        entry.Message.Should().Contain("/projection").And.Contain("503");
    }

    /// <summary>A 4xx is the caller's to fix and is not logged as the host's failure.</summary>
    [Fact]
    public async Task A_problem_the_caller_can_fix_is_not_logged_as_a_failure()
    {
        var logged = new RecordingLoggerProvider();
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureLogging(logging => logging.AddProvider(logged)));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/formtypes/{NewFormType()}/records", TestContext.Current.CancellationToken);

        ((int)response.StatusCode).Should().BeInRange(400, 499);
        logged.Entries.Should().NotContain(e => e.Category.EndsWith("FormbaseProblemHandler", StringComparison.Ordinal));
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        public System.Collections.Concurrent.ConcurrentQueue<(string Category, LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Recording(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Recording(RecordingLoggerProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.Entries.Enqueue((category, logLevel, formatter(state, exception), exception));
        }
    }

    private static async Task<HttpResponseMessage> RunProjectionOfNewTypeAsync(WebApplicationFactory<Program> factory, HttpClient client)
    {
        var type = NewFormType();
        factory.Services.GetRequiredService<InMemoryFieldHintSource>()
            .Declare(new FormTypeHints(FormTypeRef.Create(type), type, [new FieldHint("total", ColumnType.Integer)]));
        (await client.PostAsync($"/formtypes/{type}/documents",
            new StringContent("""{"total":1}""", Encoding.UTF8, "application/json"))).Dispose();

        return await client.PostAsync($"/formtypes/{type}/projection", null);
    }

    /// <summary>A store whose table creation fails with <paramref name="failure"/>; reads pass through.</summary>
    private sealed class FailingRunProjectionStore(IProjectionStore inner, Exception failure) : IProjectionStore
    {
        public Task<bool> TableExistsAsync(string tableName, CancellationToken cancellationToken = default) =>
            inner.TableExistsAsync(tableName, cancellationToken);

        public Task DropTableAsync(string tableName, CancellationToken cancellationToken = default) =>
            inner.DropTableAsync(tableName, cancellationToken);

        public Task CreateTableAsync(TableSchema schema, CancellationToken cancellationToken = default) =>
            throw failure;

        public Task ShapeTableAsync(TableSchema schema, CancellationToken cancellationToken = default) =>
            throw failure;

        public Task<int> BulkInsertAsync(string tableName, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken = default) =>
            inner.BulkInsertAsync(tableName, rows, cancellationToken);

        public Task<int> ReplaceRowsAsync(string tableName, IReadOnlyCollection<RecordKey> removeKeys, IReadOnlyCollection<DocumentId> removeDocuments, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken = default)
            => inner.ReplaceRowsAsync(tableName, removeKeys, removeDocuments, rows, cancellationToken);

        public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryAsync(string tableName, QuerySpec spec, CancellationToken cancellationToken = default) =>
            inner.QueryAsync(tableName, spec, cancellationToken);

        public Task<IReadOnlyList<AggregateGroup>> AggregateAsync(string tableName, AggregateSpec spec, CancellationToken cancellationToken = default) =>
            inner.AggregateAsync(tableName, spec, cancellationToken);
    }

    private sealed class ForeignTableProjectionStore(IProjectionStore inner) : IProjectionStore
    {
        public Task<bool> TableExistsAsync(string tableName, CancellationToken cancellationToken = default) =>
            inner.TableExistsAsync(tableName, cancellationToken);

        public Task DropTableAsync(string tableName, CancellationToken cancellationToken = default) =>
            throw new ProjectionTableOwnedElsewhereException(tableName, "writer A (owner 'a')", "writer B (owner 'b')");

        public Task CreateTableAsync(TableSchema schema, CancellationToken cancellationToken = default) =>
            inner.CreateTableAsync(schema, cancellationToken);

        // A rebuild reaches the table by shaping it, and that is where a table another writer holds is refused.
        public Task ShapeTableAsync(TableSchema schema, CancellationToken cancellationToken = default) =>
            throw new ProjectionTableOwnedElsewhereException(schema.TableName, "writer A (owner 'a')", "writer B (owner 'b')");

        public Task<int> BulkInsertAsync(string tableName, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken = default) =>
            inner.BulkInsertAsync(tableName, rows, cancellationToken);

        public Task<int> ReplaceRowsAsync(string tableName, IReadOnlyCollection<RecordKey> removeKeys, IReadOnlyCollection<DocumentId> removeDocuments, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken = default)
            => inner.ReplaceRowsAsync(tableName, removeKeys, removeDocuments, rows, cancellationToken);

        public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryAsync(string tableName, QuerySpec spec, CancellationToken cancellationToken = default) =>
            inner.QueryAsync(tableName, spec, cancellationToken);

        public Task<IReadOnlyList<AggregateGroup>> AggregateAsync(string tableName, AggregateSpec spec, CancellationToken cancellationToken = default) =>
            inner.AggregateAsync(tableName, spec, cancellationToken);
    }

    /// <summary>A schema proposer that fails exactly one way, every time — the failure under test.</summary>
    /// <summary>A hint source whose database stopped answering: the exception the driver raises, as it raises it.</summary>
    private sealed class UnreachableFieldHintSource : IFieldHintSource
    {
        private static NpgsqlException Down() =>
            new("Failed to connect to a host nobody names here", new System.Net.Sockets.SocketException());

        public Task<FormTypeHints?> GetHintsAsync(FormTypeRef type, CancellationToken cancellationToken = default) => throw Down();

        public Task<SectionSource?> GetSectionSourceAsync(FormTypeRef section, CancellationToken cancellationToken = default) => throw Down();
    }

    private sealed class ThrowingSchemaProposer(Exception toThrow) : ISchemaProposer
    {
        public Task<TableSchema?> ProposeAsync(FormTypeRef type, CancellationToken cancellationToken = default) =>
            throw toThrow;
    }
}
