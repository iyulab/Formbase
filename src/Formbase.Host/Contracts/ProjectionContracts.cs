using Formbase.Core.Projection;
using Formbase.Host.Projection;

namespace Formbase.Host.Contracts;

/// <summary>
/// What a projection run reports. A run that found no declaration is not an error — the engine
/// accepts documents without one — so it answers with <c>projected: false</c> rather than a failure
/// the caller has to distinguish from a real one.
/// </summary>
/// <param name="Projected">False when no declaration proposed a schema, so nothing was built.</param>
/// <param name="Inserted">Rows that landed in the projected table.</param>
/// <param name="ProjectedWatermark">The raw position the run reached.</param>
/// <param name="Skipped">Documents that could not be mapped, with the reason for each.</param>
/// <param name="SkippedFields">
/// Optional fields left empty in rows that did land, because the document's value could not be
/// converted to the column's type — with the document, the column and the reason for each. The row
/// is not in <see cref="Skipped"/>; fix the value in the document and run again to fill the box.
/// </param>
/// <param name="AbsentFieldCounts">
/// Per declared column, how many projected rows came from documents that did not carry the field at
/// all. An explicit null in a document is an answer and is not counted here — the projected NULL
/// conflates the two, and these counts are what makes the conflation visible. A document is held to the declaration
/// it was accepted under (<c>declarationSeq</c> on its read): a column that declaration did not yet have is not an
/// absence — it is in <paramref name="NotYetDeclaredFieldCounts"/>.
/// </param>
/// <param name="UnresolvedReferences">
/// Declared reference columns that cannot be computed because their target names no way to find its
/// record (no lookup and via field) — they read empty. A reference with that pair is computed when it
/// is read and is not listed. Named rather than silently blank: an empty column with no explanation
/// reads as absent data.
/// </param>
/// <param name="NotProjectedReason">
/// Why nothing was built, when <see cref="Projected"/> is false; null when it is true. The four
/// diagnostic lists above describe a run that happened, so on a run that built nothing they are
/// empty — and empty reads as "nothing was lost". This is what says the run did not happen and
/// what would make it happen.
/// </param>
/// <param name="Mode">
/// How the run built the table, when <see cref="Projected"/> is true; null when it is false. On an
/// incremental run, <see cref="Inserted"/> and the diagnostic lists cover only the documents appended
/// since the last projection — the table and <c>GET …/projection/skips</c> still cover everything.
/// </param>
/// <param name="NotYetDeclaredFieldCounts">
/// Per declared column, how many projected rows came from documents accepted under a declaration that did not yet have
/// the column, so the document did not leave it out. Empty when every document names a declaration that had the
/// columns, or names none (a document stored before the store kept this reads <c>declarationSeq: null</c>, and its
/// absences stay in <c>absentFieldCounts</c>); always empty for a repeated section's table.
/// </param>
/// <param name="UndeclaredFields">
/// The fields the documents this run read carry and no declared column reads, the most carried first. The values are in
/// the raw documents and not in the table. A repeated section's own fields are named by the section's projection, not its parent's.
/// </param>
/// <param name="UndeclaredFieldsTruncated">True when the documents carry more such fields than the 100 a run names.</param>
public sealed record ProjectionRunResponse(
    bool Projected,
    int Inserted,
    long ProjectedWatermark,
    IReadOnlyList<SkippedDocumentResponse> Skipped,
    IReadOnlyList<SkippedFieldResponse> SkippedFields,
    IReadOnlyDictionary<string, int> AbsentFieldCounts,
    IReadOnlyList<string> UnresolvedReferences,
    NotProjectedReasonWire? NotProjectedReason,
    ProjectionModeWire? Mode,
    IReadOnlyDictionary<string, int> NotYetDeclaredFieldCounts,
    IReadOnlyList<UndeclaredFieldResponse> UndeclaredFields,
    bool UndeclaredFieldsTruncated);

/// <summary>A field the documents carry and no declared column reads.</summary>
/// <param name="SourceKey">Where it stands in the document, written as a declared field's <c>sourceKey</c> is — declare one with it to project the field.</param>
/// <param name="Count">How many of the records the run read carry it (a repeated section's table: how many rows), an explicit null included.</param>
/// <param name="DocumentId">One document that carries it.</param>
public sealed record UndeclaredFieldResponse(string SourceKey, int Count, Guid DocumentId);

/// <summary>How a projection run built its table.</summary>
public enum ProjectionModeWire
{
    /// <summary>
    /// Dropped and rebuilt from every document: a first run, a changed declaration or table, or a table
    /// left in doubt by a failed run.
    /// </summary>
    Rebuild,

    /// <summary>
    /// Brought forward from the last projection with only the documents appended since — the same table
    /// a rebuild would have produced.
    /// </summary>
    Incremental,
}

/// <summary>
/// Why a projection run built nothing. Both mean no field hints are declared for the form type; they
/// differ in whether anything else could supply a shape, and so in what the caller does next.
/// </summary>
public enum NotProjectedReasonWire
{
    /// <summary>
    /// Nothing is declared and schema intelligence is not installed on this host, so a declaration is
    /// the only thing that can give the form type a shape. Running the projection again changes nothing.
    /// </summary>
    NoDeclaration,

    /// <summary>
    /// Nothing is declared, and the installed schema intelligence found nothing to infer a shape from —
    /// no documents yet, or none with an object body. Declare field hints, or append documents and run again.
    /// </summary>
    NothingToInfer,
}

/// <param name="DocumentId">The document that was not mapped.</param>
/// <param name="Kind">
/// What kind of failure kept it out. Null only for a skip recorded before kinds were kept; running the
/// projection again records it.
/// </param>
/// <param name="Reason">Why it could not be mapped into the declared shape, in English.</param>
/// <param name="RecordKey">The record the document stood for — the key it was sent under — or <see langword="null"/> for a document that is a record of its own.</param>
/// <param name="Field">The column that could not be filled, or the section field of a section that cannot be read; null when <paramref name="Kind"/> is.</param>
/// <param name="Row">In a repeated section's table, the position in the section (from 0) of the row that kept the document out; otherwise null.</param>
public sealed record SkippedDocumentResponse(
    Guid DocumentId, SkipKindWire? Kind, string Reason, string? RecordKey = null, string? Field = null, int? Row = null);

/// <param name="DocumentId">The document whose field was left empty; its row was projected.</param>
/// <param name="Field">The projected column left empty.</param>
/// <param name="Kind">What kind of failure emptied it; null only for a skip recorded before kinds were kept.</param>
/// <param name="Reason">Why the value could not be converted to the column's type, in English.</param>
/// <param name="RecordKey">The record the document stood for, or <see langword="null"/> for a document that is a record of its own.</param>
/// <param name="Row">In a repeated section's table, the position in the section (from 0) of the row whose box was left empty; otherwise null.</param>
public sealed record SkippedFieldResponse(
    Guid DocumentId, string Field, SkipKindWire? Kind, string Reason, string? RecordKey = null, int? Row = null);

/// <summary>What kept a document, or one field of it, out of a projection. The set is closed.</summary>
public enum SkipKindWire
{
    /// <summary>A required field the document does not carry.</summary>
    RequiredFieldAbsent,

    /// <summary>A required field the document carries as null.</summary>
    RequiredFieldNull,

    /// <summary>A value that is there and that the column's type cannot hold.</summary>
    ValueNotConvertible,

    /// <summary>A computed field whose source value it cannot be computed from.</summary>
    DerivationFailed,

    /// <summary>A repeated section the document holds in a shape that cannot be read as rows.</summary>
    SectionUnreadable,
}

/// <summary>
/// What the last completed projection dropped. Unlike <see cref="LastRunResponse"/> — which is this
/// host instance's own memory of the run it performed — this is read from the recorded projection
/// state, so it survives a restart and answers for runs another instance performed.
/// </summary>
/// <param name="Skipped">
/// The skipped documents in the order the run produced them. Empty when that run mapped every
/// document, and also empty when the form type was never projected: read
/// <c>GET /formtypes/{type}/projection</c> to tell those apart.
/// </param>
/// <param name="Count">
/// How many entries <see cref="Skipped"/> holds. Named separately because the count is the first
/// thing a caller checking "did this run lose anything" reads, and making them count an array they
/// then discard is work the answer can do for them.
/// </param>
/// <param name="SkippedFields">
/// The optional fields that run left empty in rows it did project, in the order it produced them —
/// the smaller loss next to a skipped document: the row is there, one box of it is not.
/// </param>
/// <param name="FieldCount">How many entries <see cref="SkippedFields"/> holds.</param>
public sealed record ProjectionSkipsResponse(
    IReadOnlyList<SkippedDocumentResponse> Skipped,
    int Count,
    IReadOnlyList<SkippedFieldResponse> SkippedFields,
    int FieldCount);

/// <summary>
/// Whether a form type has a queryable projection and whether it can be trusted, with the two
/// watermarks that justify the answer.
/// </summary>
/// <param name="State">See <see cref="ProjectionStateWire"/> — a caller must branch on all four.</param>
/// <param name="ProjectedWatermark">The raw position the projection reached.</param>
/// <param name="RawHead">The current head of the form type's raw stream.</param>
/// <param name="LastRun">
/// What this host instance itself observed the last time it ran this projection — <c>null</c> when
/// this host has not run it since it started. Not a durable record: a different host instance, or
/// this one after a restart, answers <c>null</c> for a form type it has genuinely projected before.
/// Run the projection again to refresh it, the same way <see cref="State"/> itself is never stale
/// information you cannot correct.
/// </param>
public sealed record ProjectionStatusResponse(
    ProjectionStateWire State,
    long ProjectedWatermark,
    long RawHead,
    LastRunResponse? LastRun);

/// <param name="InsertedCount">Rows that landed in the projected table on that run.</param>
/// <param name="SkippedCount">Documents that could not be mapped on that run.</param>
/// <param name="SkippedFieldCount">Optional fields left empty in rows that run did project.</param>
/// <param name="ObservedAt">When this host observed the run.</param>
public sealed record LastRunResponse(int InsertedCount, int SkippedCount, int SkippedFieldCount, DateTimeOffset ObservedAt)
{
    internal static LastRunResponse? FromTracked(LastProjectionRun? run) =>
        run is null ? null : new LastRunResponse(run.InsertedCount, run.SkippedCount, run.SkippedFieldCount, run.ObservedAt);
}

/// <summary>
/// The projection states as the wire names them. Declared here rather than serializing the engine's
/// own enum: the engine is free to rename or reorder its states, and a wire that followed would
/// change a published contract without anyone deciding to.
/// <para>
/// <c>unverified</c> is the value callers miss. A projection exists and names the current table, but
/// a failed rebuild left its integrity unconfirmed — treating it as <c>projected</c> means reading
/// rows nothing vouches for.
/// </para>
/// </summary>
public enum ProjectionStateWire
{
    /// <summary>No projected table exists for this form type.</summary>
    NotProjected,

    /// <summary>A projection exists and reflects the current raw head and declaration.</summary>
    Projected,

    /// <summary>A projection exists but raw documents, or the declaration, moved on after it ran.</summary>
    Stale,

    /// <summary>A projection exists but a failed rebuild left its integrity unconfirmed.</summary>
    Unverified,
}

internal static class ProjectionStateWireMapping
{
    /// <summary>
    /// Total by construction: no default arm, so a state added to the engine fails this build rather
    /// than reaching the wire under a name nobody chose. That is the whole reason the two enums are
    /// separate — the compiler is the only gate here whose reach is complete.
    /// </summary>
    // CS8524 asks for a fallback arm covering values outside the declared set — reachable only by
    // casting an arbitrary integer. Adding one would also swallow a state genuinely added to the
    // engine, which is the case this mapping exists to catch, so the warning is refused here
    // deliberately. An out-of-range cast still fails, at the point of the cast's own mistake.
#pragma warning disable CS8524
    public static SkipKindWire ToWire(this ProjectionSkipKind kind) => kind switch
    {
        ProjectionSkipKind.RequiredFieldAbsent => SkipKindWire.RequiredFieldAbsent,
        ProjectionSkipKind.RequiredFieldNull => SkipKindWire.RequiredFieldNull,
        ProjectionSkipKind.ValueNotConvertible => SkipKindWire.ValueNotConvertible,
        ProjectionSkipKind.DerivationFailed => SkipKindWire.DerivationFailed,
        ProjectionSkipKind.SectionUnreadable => SkipKindWire.SectionUnreadable,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown skip kind."),
    };

    public static ProjectionStateWire ToWire(this ProjectionState state) => state switch
    {
        ProjectionState.NotProjected => ProjectionStateWire.NotProjected,
        ProjectionState.Projected => ProjectionStateWire.Projected,
        ProjectionState.Stale => ProjectionStateWire.Stale,
        ProjectionState.Unverified => ProjectionStateWire.Unverified,
    };
#pragma warning restore CS8524
}
