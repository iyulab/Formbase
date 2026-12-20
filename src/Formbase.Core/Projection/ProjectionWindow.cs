namespace Formbase.Core.Projection;

/// <summary>
/// How much of a backlog a projection run brings forward at a time. A run that finds more new documents
/// than one window holds applies them window by window, in append order, recording each as it lands —
/// so what a run holds in memory is one window, not the backlog. A window closes on whichever bound it
/// reaches first, and always holds at least one document.
/// </summary>
/// <param name="MaxDocuments">The most documents in one window.</param>
/// <param name="MaxBytes">The most document bytes (the bodies as stored, UTF-8) in one window; the document that crosses it is the window's last.</param>
public sealed record ProjectionWindow(int MaxDocuments, long MaxBytes)
{
    /// <summary>10,000 documents or 32 MB of bodies, whichever comes first.</summary>
    public static ProjectionWindow Default { get; } = new(10_000, 32L * 1024 * 1024);

    /// <summary>The most documents in one window.</summary>
    public int MaxDocuments { get; } = MaxDocuments > 0
        ? MaxDocuments
        : throw new ArgumentOutOfRangeException(nameof(MaxDocuments), MaxDocuments, "A window holds at least one document.");

    /// <summary>The most document bytes in one window.</summary>
    public long MaxBytes { get; } = MaxBytes > 0
        ? MaxBytes
        : throw new ArgumentOutOfRangeException(nameof(MaxBytes), MaxBytes, "A window holds at least one byte.");
}
