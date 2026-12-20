using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Formbase.Core.Primitives;
using Formbase.Host.Access;
using Formbase.Host.Composition;
using Formbase.Host.Endpoints;
using Formbase.Host.ErrorHandling;
using Formbase.Host.Health;
using Formbase.Host.Mcp;
using Formbase.Host.Namespaces;
using Formbase.Host.Projection;
using Formbase.Mcp;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

// Before anything is composed: invoked with the probe flag this process is a client of a host
// already running in the same container, not a second host. Composing stores here would open a
// second connection pool on every healthcheck tick.
if (args.Contains(SelfProbe.Flag, StringComparer.Ordinal))
{
    return await SelfProbe.RunAsync("/health/ready");
}

// A configuration the host refuses — a missing or unknown setting found while composing, or a schema
// holding another namespace found as it starts — ends the process as a configuration error: its
// message written once and HostConfigurationException.ExitCode, rather than an unhandled exception
// the runtime ends like a crash.
WebApplication app;
try
{
    app = Compose(args);
}
catch (HostConfigurationException refused) when (OwnsProcess())
{
    // Nothing is logging yet: composing is what sets logging up.
    Console.Error.WriteLine(refused.Message);
    return HostConfigurationException.ExitCode;
}

// Held before running: RunAsync disposes the host's services as it returns.
var binding = app.Services.GetService<NamespaceBinding>();

try
{
    await app.RunAsync();
}
catch (HostConfigurationException) when (OwnsProcess())
{
    // A refusal found as the host starts — a schema holding another namespace, a MorphDB project that
    // does not exist. Already written: the check logs it, and the host logs the start it abandoned.
    return HostConfigurationException.ExitCode;
}

// A conflict found after startup (the database was down when the host started) stops the host
// through the ordinary shutdown path, which on its own would end the process as if nothing were wrong.
return binding is { Conflicted: true }
    ? HostConfigurationException.ExitCode
    : 0;

// Only a process this host is the entry point of is this host's to end. Run inside another one — a
// test server starting it — the refusal belongs to whoever started it, which learns of it from the
// exception; swallowing it there would leave the caller holding a host that was already disposed.
static bool OwnsProcess() => Assembly.GetEntryAssembly() == typeof(Program).Assembly;

static WebApplication Compose(string[] args)
{
    var builder = WebApplication.CreateBuilder(args);

    // The engine, over whichever stores the configuration selects. In-process by default, which is
    // what lets the host's own tests exercise the real surface without standing anything up; a
    // deployment sets Formbase:Store=Durable and supplies what that profile needs.
    builder.Services.AddFormbaseStores(builder.Configuration);

    // This host's own memory of each form type's last projection run (inserted/skipped counts) — not
    // persisted, lost on restart. A host-response addition, not a core surface change: see
    // LastProjectionRunTracker.
    builder.Services.AddSingleton<LastProjectionRunTracker>();

    // Optional, like a database extension: supply model settings and the engine infers structure for
    // what nobody declared. Supply none and the host runs exactly as it does now — the invariant is that
    // it starts without model credentials.
    builder.Services.AddSchemaIntelligence(builder.Configuration);

    // Errors answer as RFC 9457 problem details, including the ones no endpoint catches.
    // A probe is what an orchestrator asks before it sends traffic, and this host is published as an
    // image (release-docker.yml) while answering nothing of the kind -- its own compose bundle waits on
    // postgres and on the sibling's /health and then starts this service blind. Liveness and readiness
    // are separated because they mean different things to whoever is waiting: the process being up is
    // not the same as its stores answering, and conflating them makes a restart the response to an
    // outage in something else.
    builder.Services.AddHealthChecks()
        .AddCheck<StoresHealthCheck>("stores", tags: ["ready"]);

    builder.Services.AddProblemDetails();
    builder.Services.AddExceptionHandler<FormbaseProblemHandler>();

    // A parameter that will not bind has to reach the handler above, and by default it only does so
    // while developing: outside Development the framework answers the short-circuit itself, with a
    // `type` that is not in the documented table. That made the error surface depend on the name the
    // instance was started under, and the name it ships under was the one where it was wrong.
    builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);

    // The namespace this host serves. One host, one namespace; the selector is how a caller names it.
    // Resolved from the container's configuration rather than read while composing: a value read at
    // composition time is fixed before any configuration source added later can be seen.
    builder.Services.AddSingleton(sp => new NamespaceSelector(
        sp.GetRequiredService<IConfiguration>()["Formbase:Namespace"] ?? NamespaceSelector.Default));
    // Who may call: a service key, or nobody asked (the default). Read from the container's
    // configuration for the same reason as the namespace above; a key it refuses ends the host as a
    // configuration error when the pipeline is built.
    builder.Services.AddSingleton(sp => AccessKeys.From(sp.GetRequiredService<IConfiguration>()));

    // The read-only MCP door: off unless Formbase__Mcp__Enabled, and never on a host that asks for no access key.
    try
    {
        builder.Services.AddFormbaseMcp(
            builder.Configuration,
            accessKeysRequired: AccessKeys.From(builder.Configuration).Required,
            rowCeiling: Math.Min(RecordReads.MaxLimit, DocumentEndpoints.MaxPageSize));
    }
    catch (McpConfigurationException refused)
    {
        throw new HostConfigurationException(refused.Message);
    }

    builder.Services.AddScoped<IFormbaseReadPort, HostReadPort>();
    builder.Services.AddOpenApi(options =>
    {
        // The served document's OpenAPI version is part of the contract: it is what a consumer's code generator
        // reads. ASP.NET Core 11 writes 3.2 by default; stay on 3.1 until generators read 3.2.
        options.OpenApiVersion = Microsoft.OpenApi.OpenApiSpecVersion.OpenApi3_1;
        options.AddDocumentTransformer<NamespaceHeaderDocumentTransformer>();
    });

    // Enum values cross as names. Ordinals would let a reordering of the wire enum change what every
    // stored client believes it is reading, without any request or response changing shape.
    builder.Services.ConfigureHttpJsonOptions(options =>
    {
        options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        // What the served contract lists as required, a request must carry. Without this the missing member
        // was filled in with its type's default — a field read as text, a relation read as a child — and
        // stored as if declared. A null given for such a member is refused by the declaration endpoint, not
        // by RespectNullableAnnotations: that option also governs what the host writes, and a declaration
        // stored before the rule may hold a null the response has to say back.
        options.SerializerOptions.RespectRequiredConstructorParameters = true;
        // A response carries a document's body inside its own wrapping — a page of a stream holds it three levels
        // down. Intake accepts a body half as deep as this default limit, so new documents fit; a store may hold
        // deeper ones accepted before that rule, up to what the parser reads at all, and those must come back too
        // rather than fail every page they are on.
        const int responseWrappingDepth = 16;
        options.SerializerOptions.MaxDepth = DocumentBody.MaxDepth + responseWrappingDepth;
    });

    var app = builder.Build();

    app.UseExceptionHandler();
    app.UseStatusCodePages();

    // First of all: a caller without a key learns nothing else about this host, not even which
    // namespace it serves.
    app.UseMiddleware<AccessKeyMiddleware>();

    // Ahead of routing: a request addressed elsewhere must not reach an endpoint that would answer
    // from this host's own data.
    app.UseMiddleware<NamespaceSelectorMiddleware>();

    // Not documented in docs/API.md and deliberately: that page is the consumer's surface, and these
    // are the operator's. They carry no data and take no input.
    app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
    app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });
    app.MapHealthChecks("/health");

    app.MapOpenApi();
    app.MapDocumentEndpoints();
    app.MapProjectionEndpoints();
    app.MapRecordEndpoints();
    app.MapDeclarationEndpoints();
    app.MapSettingsEndpoints();
    app.MapFormbaseMcp(); // maps nothing while the door is off

    return app;
}

/// <summary>
/// Named so the test host can reference the entry point. Top-level statements otherwise compile to
/// an internal class that <c>WebApplicationFactory</c> cannot bind to.
/// </summary>
public partial class Program;
