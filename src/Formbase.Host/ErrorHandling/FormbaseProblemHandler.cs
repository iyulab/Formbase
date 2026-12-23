using System.Text.Json;
using System.Text.RegularExpressions;
using Formbase.Core.Errors;
using Formbase.SchemaIntelligence;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http.HttpResults;
using Npgsql;

namespace Formbase.Host.ErrorHandling;

/// <summary>
/// Turns the engine's refusals into problem responses a caller can act on. Each of these says a
/// different thing about what to do next, and collapsing them into one status would take that away:
/// a projection that was never built needs a run, one left unverified needs a rebuild, and a store
/// that is down needs a retry and nothing else.
/// <para>
/// It sits in front of the framework's own handler rather than inside each endpoint, so an engine
/// error raised anywhere answers the same way — including from a path added later that forgot to
/// catch it.
/// </para>
/// <para>
/// A problem the host answers with a 5xx is the host's failure, not the caller's, so its cause is logged with the
/// exception: the framework does not log an exception a handler took, and the problem names the store, not what
/// went wrong with it.
/// </para>
/// </summary>
internal sealed partial class FormbaseProblemHandler(ILogger<FormbaseProblemHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var problem = exception switch
        {
            // The engine's message names the remedy without naming a route, since the engine has none; this
            // surface does, and a caller reading «trigger a projection» has to go and find which request that is.
            NotProjectedException e => Problem(
                StatusCodes.Status409Conflict,
                "not-projected",
                "The form type has no projection yet",
                e.HasSchema ? $"{e.Message} Run one with POST /formtypes/{e.FormType}/projection." : e.Message),

            ProjectionUnverifiedException e => Problem(
                StatusCodes.Status409Conflict,
                "projection-unverified",
                "The projection's integrity is unconfirmed",
                e.Message),

            ProjectionStoreMissingException e => Problem(
                StatusCodes.Status503ServiceUnavailable,
                "projection-store-missing",
                "The projection store's location no longer exists",
                e.Message),

            ProjectionUnavailableException e => Problem(
                StatusCodes.Status503ServiceUnavailable,
                "projection-unavailable",
                "The projection store is not reachable",
                e.Message),

            // 422 rather than 409: nothing the caller could change about the stored document makes
            // this request acceptable under this key, which is what a conflict would promise. A key
            // belongs to one request (draft-ietf-httpapi-idempotency-key-header, section 2.7).
            IdempotencyKeyReusedException e => Problem(
                StatusCodes.Status422UnprocessableEntity,
                "idempotency-key-reused",
                "The idempotency key already belongs to another request",
                e.Message),

            // 410: what this id named is gone for good, so a sender that retries should stop, not wait.
            DocumentErasedException e => Problem(
                StatusCodes.Status410Gone,
                "document-erased",
                "The document was erased",
                e.Message),

            // 409: the request is fine on its own; it conflicts with another form type's declaration,
            // and moving that one (or choosing another name) makes it acceptable.
            // 409, not 503: the store answered, so retrying changes nothing — the declaration it was
            // asked to build is what the caller can change (the same shape as table-name-in-use).
            ProjectionRefusedException e => Problem(
                StatusCodes.Status409Conflict,
                "projection-refused",
                "The projection store refused the table this declaration describes",
                e.Message),

            // 409, like a refused name: the store answered and said no to a row, so retrying changes nothing — the
            // document (named) or its declaration is what the caller can change. The same type, since a caller branches on
            // «the store refused what the projection holds» and not on which part.
            ProjectionRowRefusedException e => Problem(
                StatusCodes.Status409Conflict,
                "projection-refused",
                "The projection store refused a row",
                e.Message),

            ProjectionTableOwnedElsewhereException e => Problem(
                StatusCodes.Status409Conflict,
                "projection-table-owned-elsewhere",
                "Another writer built this projected table",
                e.Message),
            // 409: the document is fine; the form type it was sent under is another's section, and
            // sending it inside the parent's document (or under another type) makes it acceptable.
            FormTypeIsASectionException e => Problem(
                StatusCodes.Status409Conflict,
                "form-type-is-a-section",
                "The form type is a repeated section of another and accepts no documents",
                e.Message),
            TableNameInUseException e => Problem(
                StatusCodes.Status409Conflict,
                "table-name-in-use",
                "Another form type already projects into this table",
                e.Message),

            // The driver's own error for a database that stopped answering after the host started — a lost connection, a timeout. Nothing
            // wraps it, so it reached the caller as an unhandled 500, which reads as a bug in the host to a caller that should simply
            // retry. Only the errors the driver itself calls transient: a query the database refused is the host's fault, and stays a 500.
            // The detail does not repeat the driver's message, which names the database's address.
            NpgsqlException { IsTransient: true } => Problem(
                StatusCodes.Status503ServiceUnavailable,
                "store-unavailable",
                "The durable store is not reachable",
                "The durable store did not answer this request. Retry it later."),

            // 400, before any store was asked: the character is the caller's to remove, and retrying the same document
            // changes nothing — which is what a 503 would have told them to do.
            UnstorableDocumentException e => Problem(
                StatusCodes.Status400BadRequest,
                "invalid-document",
                "The document cannot be stored",
                e.Message),

            IntakeException e => Problem(
                StatusCodes.Status503ServiceUnavailable,
                "intake-failed",
                "The document could not be written to the raw store",
                e.Message),

            InvalidQueryException e => Problem(
                StatusCodes.Status400BadRequest,
                "invalid-query",
                "The query could not be read",
                e.Message),

            SchemaProposalFormatException e => Problem(
                StatusCodes.Status400BadRequest,
                "schema-proposal-invalid",
                "The schema proposer's response could not be accepted",
                e.Message),

            SchemaProposerUnavailableException e => Problem(
                StatusCodes.Status503ServiceUnavailable,
                "schema-proposer-unavailable",
                "The schema proposer is not reachable",
                e.Message),

            // Binding fails before any endpoint runs, so nothing downstream can answer for it. Left
            // to the framework it surfaced as a 500: the caller sent an unreadable value and was
            // told the host had broken, which is the opposite instruction. The status comes from
            // the exception rather than a constant because the same failure carries 413 and 431 for
            // a body or headers that are too large, and those are still the caller's to act on.
            BadHttpRequestException e => Problem(
                e.StatusCode,
                "invalid-request",
                "The request could not be read",
                DescribeUnreadableRequest(e)),

            // A form type is a validated primitive, so a blank one is refused where it is
            // constructed rather than at the edge — which means every route taking one from the
            // path raises this. Translating it here rather than guarding five times is the point of
            // having a handler ahead of the endpoints: the route most likely to be missing a guard
            // is the one added after the guards were written.
            ArgumentException e => Problem(
                StatusCodes.Status400BadRequest,
                "invalid-form-type",
                "The request named something the engine cannot use",
                RefusalText.Of(e)),

            _ => null
        };

        if (problem is null)
        {
            return false;
        }

        if (problem.StatusCode >= StatusCodes.Status500InternalServerError)
        {
            LogHostFailure(logger, exception, httpContext.Request.Method, httpContext.Request.Path, problem.StatusCode);
        }

        await problem.ExecuteAsync(httpContext).ConfigureAwait(false);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "{Method} {Path} answered {Status}: the host could not do what was asked.")]
    private static partial void LogHostFailure(ILogger logger, Exception exception, string method, PathString path, int status);

    /// <summary>
    /// Says what the caller got wrong without saying what the host is made of.
    /// <para>
    /// The framework's own message for a body it could not bind names the parameter and its CLR
    /// type — "Failed to read parameter \"DeclarationRequest request\" from the request body as
    /// JSON." A caller reading that learns nothing they can act on (which field? what is allowed?)
    /// and learns one thing they should never have been told: an internal type name, on a public
    /// surface, in a repository whose language policy scrubs exactly that from published text.
    /// </para>
    /// <para>
    /// The deserializer already knows the useful half. A <see cref="JsonException"/> carries the
    /// JSON <c>Path</c> of the value it choked on, which is the answer to "which field" in the
    /// caller's own vocabulary — the document they sent, not the type we bound it to. Its own
    /// message is not reused: it names the CLR target type too.
    /// </para>
    /// </summary>
    private static string DescribeUnreadableRequest(BadHttpRequestException exception)
    {
        if (exception.InnerException is not JsonException json)
        {
            // No JSON underneath. A value that would not convert to the parameter's type is the one
            // message here that describes the host: it names the CLR type ("Nullable<int> limit").
            if (UnconvertibleValue(exception.Message) is { } unconvertible)
            {
                return unconvertible;
            }

            // The rest -- a body too large, headers too long, a malformed chunked stream -- describes
            // the request rather than the host, so the framework's message is the caller's answer already.
            return exception.Message;
        }

        // "$" is the document itself, not a field inside it -- a truncated or malformed body stops
        // at the root. Reporting it as "the value at '$'" would send the caller looking for a field
        // that is not what went wrong.
        var at = string.IsNullOrEmpty(json.Path) || json.Path == "$" ? null : json.Path;
        if (MissingMembers(json.Message) is { } missing)
        {
            return $"The request body leaves out a required member{(at is null ? string.Empty : $" at '{at}'")}: {missing}. "
                + "See docs/API.md for the shape of this request.";
        }

        var position = json.LineNumber is null
            ? null
            : $" (line {json.LineNumber + 1}, position {json.BytePositionInLine + 1})";

        return at is null
            ? $"The request body is not valid JSON{position}."
            : $"The request body could not be read: the value at '{at}' is not one this field accepts{position}. "
              + "See docs/API.md for the shape of this request.";
    }

    /// <summary>
    /// The members the deserializer says a body left out, as the caller would write them, or null for any
    /// other failure. Only the quoted JSON names are taken from its message, which also names the CLR type.
    /// </summary>
    private static string? MissingMembers(string message)
    {
        const string Marker = "missing required properties including:";
        var from = message.IndexOf(Marker, StringComparison.Ordinal);
        if (from < 0)
        {
            return null;
        }

        var names = QuotedName().Matches(message[(from + Marker.Length)..]).Select(m => m.Value).ToList();
        return names.Count > 0 ? string.Join(", ", names) : null;
    }

    [GeneratedRegex("'[A-Za-z][A-Za-z0-9]*'")]
    private static partial Regex QuotedName();

    /// <summary>
    /// The framework words a query or route value that will not convert as <c>Failed to bind parameter "Nullable&lt;int&gt; limit" from "abc".</c>
    /// -- a CLR type name the caller never wrote, and no hint of what would have been accepted. The parameter's
    /// name is the one the caller sent (the documented query or route name), so it stays; the type becomes
    /// what a caller can act on. A type this does not recognise is left out rather than shown.
    /// </summary>
    private static string? UnconvertibleValue(string message)
    {
        if (FailedToBind().Match(message) is not { Success: true } match)
        {
            return null;
        }

        var value = match.Groups["value"].Value;
        if (value.Length > MaxEchoedValue)
        {
            value = string.Concat(value.AsSpan(0, MaxEchoedValue), "…");
        }

        var expected = ExpectedForm(match.Groups["type"].Value);
        return $"The value '{value}' is not valid for the parameter '{match.Groups["name"].Value}'"
            + (expected is null ? "." : $": expected {expected}.");
    }

    private const int MaxEchoedValue = 40;

    private static string? ExpectedForm(string clrTypeName) =>
        (clrTypeName.StartsWith("Nullable<", StringComparison.Ordinal) ? clrTypeName["Nullable<".Length..^1] : clrTypeName) switch
        {
            "int" or "long" or "short" or "byte" or "uint" or "ulong" or "ushort" or "sbyte" => "a whole number",
            "double" or "float" or "decimal" => "a number",
            "bool" => "true or false",
            "Guid" => "a UUID",
            "DateTime" or "DateTimeOffset" => "a date and time in ISO 8601 form",
            _ => null,
        };

    [GeneratedRegex(@"^Failed to bind parameter ""(?<type>[^""]+?) (?<name>[^ ""]+)"" from ""(?<value>.*)""\.$", RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex FailedToBind();

    /// <summary>
    /// <c>type</c> is a relative reference rather than an invented absolute URL: it identifies the
    /// problem stably and resolves against whatever host is actually serving, instead of naming a
    /// site that may not exist.
    /// </summary>
    private static ProblemHttpResult Problem(int status, string slug, string title, string detail) =>
        TypedResults.Problem(
            detail: detail,
            statusCode: status,
            title: title,
            type: $"/problems/{slug}");
}
