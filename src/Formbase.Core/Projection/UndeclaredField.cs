using Formbase.Core.Primitives;

namespace Formbase.Core.Projection;

/// <summary>
/// A field the documents carry and no column of the form type's shape reads: a renamed field sent under its new name, a field
/// added at the sender, one never declared. The value is kept in the raw document, and nothing of it is in the table.
/// </summary>
/// <param name="SourceKey">
/// Where the field stands in the document, written as a column's source key is
/// (<see cref="Schema.FieldHint.SourceKey"/>), so declaring a column with it reads the field: a top-level member's name, or a JSON Pointer to a
/// member of an object some column reads only in part.
/// </param>
/// <param name="Count">
/// How many of the records the run read carry it — for a repeated section's table, how many rows. An explicit
/// <c>null</c> is carried; a record whose document could not be projected still counts.
/// </param>
/// <param name="DocumentId">The first document the run found it in — one to open and look at.</param>
public sealed record UndeclaredField(string SourceKey, int Count, DocumentId DocumentId);
