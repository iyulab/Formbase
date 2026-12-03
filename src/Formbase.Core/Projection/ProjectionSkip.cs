using Formbase.Core.Primitives;

namespace Formbase.Core.Projection;

/// <summary>
/// A document the projector could not map into the target schema. Recorded, not thrown:
/// a mapping failure skips one document and never corrupts the raw source of truth.
/// </summary>
/// <param name="DocumentId">The document that was skipped.</param>
/// <param name="Kind">
/// What kind of failure kept it out. Null only for a skip a store recorded before kinds were kept; the
/// next projection after the upgrade rebuilds and records it.
/// </param>
/// <param name="Reason">Why it could not be mapped, in English.</param>
/// <param name="Key">
/// The record the document stood for, or null for a document that is a record of its own — what lets a
/// later correction of that record withdraw this skip without rebuilding the projection.
/// </param>
/// <param name="Field">
/// The field that kept it out: the projected column that could not be filled, or, for
/// <see cref="ProjectionSkipKind.SectionUnreadable"/>, the section field. Null when <paramref name="Kind"/> is.
/// </param>
/// <param name="Row">
/// In a repeated section's table, the position in the section (from 0) of the row that kept the
/// document out; null when the failure is not one row's.
/// </param>
public sealed record ProjectionSkip(
    DocumentId DocumentId, ProjectionSkipKind? Kind, string Reason, RecordKey? Key = null, string? Field = null, int? Row = null);
