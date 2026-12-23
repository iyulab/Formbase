namespace Formbase.Core.Primitives;

/// <summary>What an erasure takes the content of: one document, or every document of one record.</summary>
public sealed record ErasureTarget
{
    /// <summary>The one document, or null when a record is named.</summary>
    public DocumentId? Document { get; }

    /// <summary>The record, or null when a document is named.</summary>
    public RecordKey? Record { get; }

    private ErasureTarget(DocumentId? document, RecordKey? record)
    {
        Document = document;
        Record = record;
    }

    /// <summary>One document. Where it was its record's latest, the record leaves the projection: an earlier version does not come back.</summary>
    public static ErasureTarget Of(DocumentId document) => new(document, null);

    /// <summary>Every document stored so far under <paramref name="record"/>. One appended later under the same key is a record again.</summary>
    public static ErasureTarget Of(RecordKey record) => new(null, record);

    /// <summary>Whether <paramref name="document"/> is one of those meant.</summary>
    public bool Covers(StoredDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return Document is { } id ? document.Id == id : document.Key == Record;
    }
}
