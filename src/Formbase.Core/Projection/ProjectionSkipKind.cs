namespace Formbase.Core.Projection;

/// <summary>
/// What kept a document, or one field of it, out of a projection — the closed set behind every
/// <see cref="ProjectionSkip"/> and <see cref="ProjectionFieldSkip"/>, for a caller that says it in
/// its own words. The <c>Reason</c> beside it is English detail for whoever reads it as written, not
/// something to parse.
/// </summary>
public enum ProjectionSkipKind
{
    /// <summary>A required field the document does not carry. Skips the document.</summary>
    RequiredFieldAbsent,

    /// <summary>A required field the document carries as null. Skips the document.</summary>
    RequiredFieldNull,

    /// <summary>A value that is there and that the column's type cannot hold.</summary>
    ValueNotConvertible,

    /// <summary>A computed field (<see cref="Schema.FieldDerivation"/>) whose source value it cannot be computed from.</summary>
    DerivationFailed,

    /// <summary>A repeated section the document holds in a shape that cannot be read as rows. Skips the document.</summary>
    SectionUnreadable,
}
