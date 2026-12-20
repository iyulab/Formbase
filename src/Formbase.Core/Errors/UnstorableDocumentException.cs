namespace Formbase.Core.Errors;

/// <summary>
/// A document or record key carries something intake refuses: the character U+0000 or half of a surrogate pair,
/// which PostgreSQL's <c>jsonb</c> and <c>text</c> refuse for good, or nesting deeper than
/// <see cref="Primitives.DocumentBody.MaxIntakeDepth"/>, which could be stored and not handed back to an ordinary
/// reader. It is refused before any store is asked and the same on every store: left to the store it would be
/// refused by one and kept by another, and the refusal would come back wrapped as an intake failure a caller reads
/// as «try again». Nothing was stored.
/// </summary>
public sealed class UnstorableDocumentException : FormbaseException
{
    /// <summary>Where it is: a JSON path in the body, the object whose property name carries it, or the record key.</summary>
    public string Location { get; }

    /// <summary>What was found there.</summary>
    public Primitives.UnstorableReason Reason { get; }

    public UnstorableDocumentException(string location, Primitives.UnstorableReason reason = Primitives.UnstorableReason.NulCharacter)
        : base(Describe(location, reason))
    {
        Location = location;
        Reason = reason;
    }

    private static string Describe(string location, Primitives.UnstorableReason reason) => reason switch
    {
        Primitives.UnstorableReason.NestedTooDeep =>
            $"The document cannot be stored: {location} is nested deeper than {Primitives.DocumentBody.MaxIntakeDepth} levels of objects and arrays, the most a document may have. Flatten it and send the document again.",
        Primitives.UnstorableReason.UnpairedSurrogate =>
            $"The document cannot be stored: {location} contains half of a surrogate pair (an escape such as \\ud800 without its other half), which a durable store may not be able to hold. Remove it and send the document again.",
        _ =>
            $"The document cannot be stored: {location} contains the character U+0000, which a durable store may not be able to hold. Remove it and send the document again.",
    };
}
