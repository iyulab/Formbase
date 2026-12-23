using System.Text.Json;

namespace Formbase.Host.Contracts;

/// <summary>
/// What intake answers: the document's identity, which is also the idempotency key for any repeat
/// of the same submission.
/// </summary>
/// <param name="DocumentId">Identity of the stored document.</param>
/// <param name="FormType">The form type the document was accepted under.</param>
/// <param name="RecordKey">The record the document belongs to, when the request named one.</param>
public sealed record AcceptedDocumentResponse(Guid DocumentId, string FormType, string? RecordKey = null);

/// <summary>
/// A document as the raw store holds it. The body is returned as it was sent — the store keeps it
/// verbatim, and reinterpreting it on the way out would make the reply a different document from
/// the one that was accepted.
/// </summary>
/// <param name="DocumentId">Identity of the stored document.</param>
/// <param name="FormType">The form type the document was accepted under.</param>
/// <param name="Watermark">Position in the form type's append-only stream.</param>
/// <param name="AppendedAt">When the document entered the raw store.</param>
/// <param name="Body">The document content, verbatim — null for a retirement, and for a document whose content was erased.</param>
/// <param name="RecordKey">The record the document belongs to, or null for a record of its own.</param>
/// <param name="Retired">
/// Whether this document retires <paramref name="RecordKey"/> rather than carrying content. Stated rather
/// than implied by a null body, because a document whose content is the JSON value <c>null</c> has a null
/// body too.
/// </param>
/// <param name="DeclarationSeq">
/// The declaration the document was accepted under, by its place in the form type's declaration history
/// (<c>GET /formtypes/{type}/declaration/history</c> lists the places; <c>?seq=N</c> reads one): <c>0</c> when no
/// declaration was in force, null when it is not known — the document was stored before the store kept this,
/// or it is a retirement. Stamped once at intake, so a declaration written later does not change it.
/// </param>
/// <param name="Erased">When and why the content was erased, or null for a document that still holds it. An erased document is not a retirement: <paramref name="Retired"/> stays false.</param>
public sealed record StoredDocumentResponse(
    Guid DocumentId,
    string FormType,
    long Watermark,
    DateTimeOffset AppendedAt,
    JsonElement? Body,
    string? RecordKey,
    bool Retired,
    int? DeclarationSeq = null,
    ErasedResponse? Erased = null);

/// <summary>That a document's content was erased.</summary>
/// <param name="At">When.</param>
/// <param name="Reason">Why, as whoever erased it gave it.</param>
public sealed record ErasedResponse(DateTimeOffset At, string Reason);

/// <summary>Asks for the content of one document, or of every document of one record, to be erased. Exactly one of the two is named.</summary>
/// <param name="Reason">Why, in one line of at most 200 characters. It is kept and read back with the document: do not repeat in it what is being erased.</param>
/// <param name="RecordKey">The record, every document of which loses its content.</param>
/// <param name="DocumentId">The one document that loses its content.</param>
public sealed record ErasureRequest(string Reason, string? RecordKey = null, Guid? DocumentId = null);

/// <summary>What an erasure did, and what it could not reach.</summary>
/// <param name="FormType">The form type the documents were accepted under.</param>
/// <param name="Documents">The documents that hold no content now, oldest first — those erased by an earlier request included, with their first reason.</param>
/// <param name="ProjectionCleared">Whether every projected table was seen without the content. False: the raw content is erased and a table may still answer it — send the request again.</param>
/// <param name="UnclearedTables">The tables that may still hold it, when they are known.</param>
/// <param name="NotReached">Where the content may still be that this host cannot erase it from.</param>
public sealed record ErasureResponse(
    string FormType,
    IReadOnlyList<ErasedDocumentResponse> Documents,
    bool ProjectionCleared,
    IReadOnlyList<string> UnclearedTables,
    IReadOnlyList<string> NotReached);

/// <summary>One document whose content is gone.</summary>
/// <param name="DocumentId">Identity of the document, which keeps its place in the stream.</param>
/// <param name="Watermark">That place.</param>
/// <param name="RecordKey">The record it belongs to, or null.</param>
/// <param name="Erased">When and why.</param>
public sealed record ErasedDocumentResponse(Guid DocumentId, long Watermark, string? RecordKey, ErasedResponse Erased);

/// <summary>
/// A page of a form type's raw stream. Each document has the shape a single read returns, so a
/// caller that pages the stream and a caller that reads one document see the same thing.
/// </summary>
/// <param name="Documents">The documents after the requested watermark, oldest first.</param>
/// <param name="RawHead">
/// The form type's latest watermark when the page was read. The page never reaches past it: when the
/// last document's watermark equals it, the caller has read everything; when it is lower, the next
/// page starts after that watermark.
/// </param>
public sealed record DocumentPageResponse(IReadOnlyList<StoredDocumentResponse> Documents, long RawHead);

/// <summary>One row of a repeated section, cut from a parent document the way the section's projection cuts it.</summary>
/// <param name="Position">The item's position in the parent's section array, from 0.</param>
/// <param name="Name">
/// What a claim grounded in this row cites: the parent <em>document's</em> id, a slash, and the position — the version of the
/// record the row was cut from. Take it as given; do not put it together from the document id and the position.
/// </param>
/// <param name="Record">The row's record identity as the section's projection names it (<c>fb_record</c>): the parent's record key when it has one, else its document id, a slash, and the position.</param>
/// <param name="Body">The item, with the parent's key value written under the section's key field.</param>
public sealed record SectionRowResponse(int Position, string Name, string Record, JsonElement Body);

/// <summary>A parent document of a page of a section's rows, with the rows it holds.</summary>
/// <param name="DocumentId">Identity of the parent document.</param>
/// <param name="Watermark">Position in the parent's append-only stream.</param>
/// <param name="RecordKey">The record the parent document belongs to, or null for a record of its own.</param>
/// <param name="Retired">Whether the parent document retires <paramref name="RecordKey"/>; it holds no rows.</param>
/// <param name="Erased">When and why the parent document's content was erased, or null; an erased document holds no rows.</param>
/// <param name="Rows">The rows the document holds, in array order; empty when it holds none or its section cannot be read.</param>
/// <param name="Refusal">Why the document's section cannot be read (an item that is not a row, a section that is not an array), or null — the section projection skips such a document, so its rows are read nowhere.</param>
public sealed record SectionDocumentResponse(Guid DocumentId, long Watermark, string? RecordKey, bool Retired, IReadOnlyList<SectionRowResponse> Rows, string? Refusal, ErasedResponse? Erased = null);

/// <summary>
/// A page of a repeated section's rows, read from its parent's raw stream: each parent document with the rows it holds. The
/// watermarks and the head are the parent's — a section has no documents of its own.
/// </summary>
/// <param name="Documents">The parent's documents after the requested watermark, oldest first.</param>
/// <param name="RawHead">The parent stream's head when the page was read; continue until the last watermark received equals it.</param>
public sealed record SectionRowPageResponse(IReadOnlyList<SectionDocumentResponse> Documents, long RawHead);

