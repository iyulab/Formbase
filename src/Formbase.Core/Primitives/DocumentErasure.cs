namespace Formbase.Core.Primitives;

/// <summary>
/// Says that a stored document's content was erased: when, and why. The document keeps its place — its id, watermark,
/// record key and append time — so the stream still says that something was there and in what order; only what it said is gone.
/// </summary>
/// <param name="At">When the content was erased.</param>
/// <param name="Reason">Why, in one line, as whoever erased it gave it. It is kept and read back, so it must not repeat what was erased.</param>
public sealed record DocumentErasure(DateTimeOffset At, string Reason)
{
    /// <summary>The longest reason accepted. A reason is a line, and a long one is where erased content gets copied to.</summary>
    public const int MaxReasonLength = 200;

    /// <summary>Whether <paramref name="reason"/> can be one: a non-blank line of at most <see cref="MaxReasonLength"/> characters that every store can hold.</summary>
    public static bool IsReason(string? reason) =>
        !string.IsNullOrWhiteSpace(reason)
        && reason.Length <= MaxReasonLength
        && !reason.Any(char.IsControl)
        && !HasUnpairedSurrogate(reason);

    private static bool HasUnpairedSurrogate(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (i + 1 < text.Length && char.IsSurrogatePair(text[i], text[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(text[i]))
            {
                return true;
            }
        }

        return false;
    }
}
