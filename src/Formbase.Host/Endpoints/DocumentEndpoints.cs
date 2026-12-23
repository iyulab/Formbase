using System.Text.Json;
using Formbase.Core;
using Formbase.Core.Errors;
using Formbase.Core.Primitives;
using Formbase.Host.Access;
using Formbase.Host.Contracts;
using Microsoft.AspNetCore.Mvc;

namespace Formbase.Host.Endpoints;

/// <summary>
/// Intake and raw reads — the operations that hold whatever a form type's declaration and projection
/// are doing. Accepting a document never requires a declaration, and reading documents back — one by
/// id, or a form type's stream page by page — is always available, so these are the endpoints a
/// caller can rely on before anything else exists.
/// </summary>
internal static class DocumentEndpoints
{
    /// <summary>
    /// The idempotency key travels in a header rather than in the body because the body is stored
    /// verbatim: a key written into it would become part of the document the caller sent.
    /// </summary>
    internal const string IdempotencyKeyHeader = "Idempotency-Key";

    /// <summary>The page a stream read returns when the caller names no size.</summary>
    internal const int DefaultPageSize = 100;

    /// <summary>The largest page a stream read returns — one request holds one page in memory.</summary>
    internal const int MaxPageSize = 1000;

    public static IEndpointRouteBuilder MapDocumentEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/formtypes/{type}/documents", AcceptAsync)
            .WithName("AcceptDocument")
            .WithSummary("Accepts a document into the raw store")
            .WithDescription(
                "The document is stored verbatim; no declaration is required. " +
                "An object naming a property twice is refused with 400. " +
                "A form type that is a repeated section of another accepts no documents of its own and is " +
                "refused with 409: its rows are sent inside the parent document. " +
                "Send an Idempotency-Key header to make re-submission safe: the same key with the same " +
                "request returns the same document without appending a second copy. A key already used " +
                "for another request (another form type, record key, or body) is refused with 422, and one whose document was erased with 410. " +
                "Name a `recordKey` to make the document a correction of that record: the projection shows " +
                "only the record's latest document. Without one, the document is a record of its own.")
            .Produces<AcceptedDocumentResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status410Gone)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        routes.MapPost("/formtypes/{type}/erasures", EraseAsync)
            .WithName("EraseContent")
            .WithSummary("Erases the content of a document or of a record")
            .WithDescription(
                "Takes the content of one document (`documentId`), or of every document of one record (`recordKey`), out of the raw " +
                "store and then out of the projected tables. It cannot be undone, and only a key configured under " +
                "`Formbase:Access:EraseKeys` may ask for it: a host without one refuses everybody with 403. The documents keep " +
                "their place in the stream — id, watermark, record key, time — and read back with a null `body` and `erased`, " +
                "which gives the time and the `reason`. The reason is kept: do not repeat in it what is being erased. " +
                "A record whose latest document is erased leaves the projection, and its earlier version does not come back. " +
                "`projectionCleared: false` means the raw content is gone and a table may still answer it: send the request " +
                "again, which is always safe. `notReached` names where the content may still be. To take a record out and " +
                "keep its history, retire it instead.")
            .Produces<ErasureResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        routes.MapGet("/formtypes/{type}/documents", ListAsync)
            .WithName("ListDocuments")
            .WithSummary("Reads a page of a form type's raw stream")
            .WithDescription(
                "Documents come back as they were accepted, oldest first, after the `after` watermark " +
                "(default 0, the start of the stream) — whether or not the form type has a declaration " +
                "or a projection, so fields nothing has declared are readable here. `limit` defaults to " +
                "100 and is at most 1000; `limit=0` reads only `rawHead`. The page never reaches past " +
                "`rawHead`, so a caller continues from the last watermark it received until that " +
                "watermark equals `rawHead`.")
            .Produces<DocumentPageResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest);

        routes.MapGet("/formtypes/{type}/rows", ListRowsAsync)
            .WithName("ListSectionRows")
            .WithSummary("Reads a page of a repeated section's rows")
            .WithDescription(
                "A repeated section has no documents of its own: its rows are cut from the documents of the parent it " +
                "belongs to. This reads the parent's stream the way `ListDocuments` does — oldest first, after the `after` " +
                "watermark (the parent's), `limit` defaults to 100 and is at most 1000 — and answers each parent document " +
                "with the rows it holds, cut the way the section's projection cuts them. Each row's `name` is what a claim " +
                "grounded in it cites (the parent document's id, a slash, the position): take it as given. `record` is the " +
                "row's record identity in the projection. A document whose section cannot be read answers `refusal` and no " +
                "rows, as the projection skips it; a retirement holds none. A form type that is not a repeated section is " +
                "refused with 404.")
            .Produces<SectionRowPageResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        routes.MapGet("/documents/{id:guid}", GetAsync)
            .WithName("GetDocument")
            .WithSummary("Reads a stored document")
            .WithDescription(
                "Reads from the raw store, which is the source of truth. This answers whether or not " +
                "the form type has ever been projected.")
            .Produces<StoredDocumentResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        return routes;
    }

    private static async Task<IResult> AcceptAsync(
        string type,
        [FromHeader(Name = IdempotencyKeyHeader)] string? idempotencyKey,
        string? recordKey,
        HttpRequest request,
        FormbaseEngine engine,
        CancellationToken cancellationToken)
    {
        // A blank form type is refused by FormTypeRef.Create below and translated by the problem
        // handler, so it is not guarded here — one answer, not two that can drift.
        if (!TryReadIdempotencyKey(idempotencyKey, out var idempotencyId, out var problem))
        {
            return problem;
        }

        // The record key travels in the query, not a header (a key is the caller's own string, often not
        // ASCII) and not the body (stored verbatim). Present but blank is refused rather than read as
        // absent: the caller meant to name a record, and treating it as none would add a second record.
        RecordKey? key = null;
        if (recordKey is not null)
        {
            if (string.IsNullOrWhiteSpace(recordKey))
            {
                return Problem("recordKey must not be blank; omit it to make the document a record of its own.");
            }

            key = RecordKey.Create(recordKey);
        }

        DocumentBody body;
        try
        {
            using var document = await JsonDocument.ParseAsync(request.Body, DocumentBody.ParseOptions, cancellationToken)
                .ConfigureAwait(false);

            // A document is a set of fields, so only a JSON object is one. Anything else could not be projected under
            // any declaration, and storing it would answer a caller that posted a list of documents to this route
            // with a success that holds one document whose body is that list.
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Problem(
                    $"A document is a JSON object of fields; the request body is {Describe(document.RootElement.ValueKind)}. " +
                    "To store several documents, post each one on its own.");
            }

            body = DocumentBody.From(document.RootElement);
        }
        catch (JsonException ex)
        {
            return Problem($"The request body is not valid JSON: {ex.Message}");
        }
        catch (InvalidOperationException)
        {
            // Not a JsonException, and only this: to refuse a name given twice the parser reads every property name
            // as text, and a name holding half of a surrogate pair cannot be read as one. The same half pair in a
            // string value parses and is refused by intake; a name is answered the same way.
            throw new UnstorableDocumentException("a property name", UnstorableReason.UnpairedSurrogate);
        }

        var id = await engine.AcceptAsync(FormTypeRef.Create(type), body, idempotencyId, key, cancellationToken)
            .ConfigureAwait(false);

        // A repeat of an accepted key answers exactly as the first call did — that identity is the
        // whole point of the key, so the reply must not encode which attempt this was.
        return Results.Created($"/documents/{id.Value}", new AcceptedDocumentResponse(id.Value, type, key?.Value));
    }

    /// <summary>Where erased content may still be: said with every erasure, so that «erased» is not read as more than it is.</summary>
    private static readonly string[] NotReached =
    [
        "backups of the stores",
        "the database's own log, and space it has not reused yet",
        "whoever read the content before: applications, exports and webhooks of the projected table, a configured model",
    ];

    private static async Task<IResult> EraseAsync(
        string type,
        ErasureRequest request,
        HttpRequest http,
        AccessKeys keys,
        FormbaseEngine engine,
        CancellationToken cancellationToken)
    {
        var formType = FormTypeRef.Create(type);
        if (!keys.MayErase(http))
        {
            return Results.Problem(
                detail: "Erasing takes a key configured under Formbase:Access:EraseKeys, and this request presented none of them.",
                statusCode: StatusCodes.Status403Forbidden,
                title: "Erasing is not allowed",
                type: "/problems/erasure-not-allowed");
        }

        if (!DocumentErasure.IsReason(request.Reason))
        {
            return Problem($"reason must be one line of at most {DocumentErasure.MaxReasonLength} characters.");
        }

        if (request.RecordKey is null == request.DocumentId is null || request.RecordKey is not null && string.IsNullOrWhiteSpace(request.RecordKey))
        {
            return Problem("Name what to erase: either recordKey, not blank, or documentId.");
        }

        var target = request.DocumentId is { } id ? ErasureTarget.Of(DocumentId.From(id)) : ErasureTarget.Of(RecordKey.Create(request.RecordKey!));
        var result = await engine.EraseAsync(formType, target, request.Reason, cancellationToken).ConfigureAwait(false);
        return result.Documents.Count == 0
            ? Results.Problem(
                detail: $"The form type '{type}' has no document with content under that {(request.DocumentId is null ? "record key" : "id")}.",
                statusCode: StatusCodes.Status404NotFound,
                title: "No such document",
                type: "/problems/no-such-document")
            : Results.Ok(new ErasureResponse(
                type,
                [.. result.Documents.Select(d => new ErasedDocumentResponse(d.Id.Value, d.Watermark.Value, d.Key?.Value, DocumentReads.ToResponse(d.Erasure)!))],
                result.ProjectionCleared,
                result.UnclearedTables,
                NotReached));
    }

    /// <summary>
    /// Reads the <see cref="IdempotencyKeyHeader"/> header: absent is no key, and anything but a UUID is
    /// refused with the problem to return.
    /// </summary>
    internal static bool TryReadIdempotencyKey(string? header, out DocumentId? idempotencyId, out IResult problem)
    {
        idempotencyId = null;
        problem = Results.Empty;
        if (string.IsNullOrEmpty(header))
        {
            return true;
        }

        if (!Guid.TryParse(header, out var key))
        {
            problem = Problem(
                $"The {IdempotencyKeyHeader} header must be a UUID. It becomes the document's " +
                "identity, so a value that cannot be one would silently stop deduplicating.");
            return false;
        }

        idempotencyId = DocumentId.From(key);
        return true;
    }

    private static async Task<IResult> ListAsync(
        string type,
        long? after,
        int? limit,
        FormbaseEngine engine,
        CancellationToken cancellationToken)
    {
        if (after is < 0)
        {
            return Problem(DocumentReads.NegativeAfter);
        }

        // Refused rather than clamped: a caller who asked for more than a page holds and silently
        // received fewer would read the short page as the end of the stream.
        if (limit is < 0 or > MaxPageSize)
        {
            return Problem($"limit must be between 0 and {MaxPageSize}.");
        }

        return Results.Ok(await DocumentReads.ListAsync(engine, type, after ?? 0, limit ?? DefaultPageSize, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<IResult> ListRowsAsync(
        string type,
        long? after,
        int? limit,
        FormbaseEngine engine,
        CancellationToken cancellationToken)
    {
        if (after is < 0)
        {
            return Problem(DocumentReads.NegativeAfter);
        }

        if (limit is < 0 or > MaxPageSize)
        {
            return Problem($"limit must be between 0 and {MaxPageSize}.");
        }

        return await DocumentReads.ListSectionRowsAsync(engine, type, after ?? 0, limit ?? DefaultPageSize, cancellationToken).ConfigureAwait(false) is { } page
            ? Results.Ok(page)
            : Results.Problem(
                detail: $"'{type}' is not a repeated section of another form type, so it has no rows to read.",
                statusCode: StatusCodes.Status404NotFound,
                title: "Not a repeated section",
                type: "/problems/not-a-section");
    }

    private static async Task<IResult> GetAsync(
        Guid id,
        FormbaseEngine engine,
        CancellationToken cancellationToken)
    {
        var stored = await DocumentReads.GetAsync(engine, id, cancellationToken).ConfigureAwait(false);

        return stored is null
            ? Results.Problem(
                detail: $"No document with id '{id}'.",
                statusCode: StatusCodes.Status404NotFound,
                title: "No such document",
                type: "/problems/no-such-document")
            : Results.Ok(stored);
    }

    private static string Describe(JsonValueKind kind) => kind switch
    {
        JsonValueKind.Array => "an array",
        JsonValueKind.String => "a string",
        JsonValueKind.Number => "a number",
        JsonValueKind.True or JsonValueKind.False => "a boolean",
        JsonValueKind.Null => "null",
        _ => "not an object",
    };

    private static IResult Problem(string detail) =>
        Results.Problem(
            detail: detail,
            statusCode: StatusCodes.Status400BadRequest,
            title: "The request could not be read",
            type: "/problems/invalid-request");
}
