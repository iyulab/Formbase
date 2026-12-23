namespace Formbase.Core.Primitives;

/// <summary>What an erasure did.</summary>
/// <param name="Documents">
/// The documents that hold no content now, in watermark order — those erased earlier included, with their first
/// reason. Empty when the form type holds no document with content under the target; nothing was done then.
/// </param>
/// <param name="ProjectionCleared">
/// Whether every projected table that could hold the content was seen without it. When false the raw content is erased all
/// the same and a table may still answer it: erase again (it is safe to repeat), or project the form type anew.
/// </param>
/// <param name="UnclearedTables">The tables that may still hold it, when they are known.</param>
public sealed record ErasureResult(IReadOnlyList<StoredDocument> Documents, bool ProjectionCleared, IReadOnlyList<string> UnclearedTables);
