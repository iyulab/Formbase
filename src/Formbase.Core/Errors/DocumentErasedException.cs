using Formbase.Core.Primitives;

namespace Formbase.Core.Errors;

/// <summary>
/// A request came in under the id of a document whose content was erased. It is not stored: a sender that retries would
/// otherwise put back what was taken out. Nothing can tell whether it is the same request — the content it would be
/// compared with is gone — so every request under the id is refused.
/// </summary>
public sealed class DocumentErasedException : FormbaseException
{
    /// <summary>The erased document's id.</summary>
    public DocumentId Id { get; }

    public DocumentErasedException(DocumentId id)
        : base($"The document '{id.Value}' was erased, so nothing is stored under its id again. Drop the request, or send new content under a new id.")
    {
        Id = id;
    }
}
