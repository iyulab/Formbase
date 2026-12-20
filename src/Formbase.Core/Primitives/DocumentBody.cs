using System.Text.Json;

namespace Formbase.Core.Primitives;

/// <summary>
/// The opaque content of a document. The engine stores it verbatim at intake and does not
/// interpret its structure there; only the projector reads fields out of it against a schema.
/// Backed by a detached <see cref="JsonElement"/> so it survives the source document's disposal.
/// <para>
/// An object that names one property twice is refused. JSON leaves its meaning open (RFC 8259 §4) and
/// I-JSON forbids it (RFC 7493 §2.3); stores disagree on it — PostgreSQL's <c>jsonb</c> keeps only the
/// last value — so accepting it would store one body and give back another, depending on the store.
/// </para>
/// </summary>
public sealed class DocumentBody
{
    /// <summary>The document content as a JSON value.</summary>
    public JsonElement Root { get; }

    private DocumentBody(JsonElement root) => Root = root;

    /// <summary>
    /// How deeply a body can nest objects and arrays and still be read at all — by this parser, from a request or
    /// back from a store. Whatever writes a body out inside something else (a response, a page of a stream) has to
    /// allow this much plus its own wrapping.
    /// </summary>
    public const int MaxDepth = 64;

    /// <summary>
    /// How deeply a body may nest to be accepted. Half of <see cref="MaxDepth"/>, which is also the limit most JSON
    /// readers and the MCP SDK apply to a whole message: a stored document comes back wrapped — in a page of its
    /// stream, in a tool result, in whatever a consumer builds around it — and one that fills the limit by itself
    /// is a document no ordinary reader can be handed.
    /// </summary>
    public const int MaxIntakeDepth = 32;

    /// <summary>
    /// The options a body is parsed with: duplicate property names and nesting deeper than
    /// <see cref="MaxDepth"/> are refused while reading, so a caller parsing a body itself can refuse it the same way.
    /// Intake refuses more (<see cref="FindUnstorable()"/>); a store reads back what it already holds with these.
    /// </summary>
    public static JsonDocumentOptions ParseOptions { get; } = new() { AllowDuplicateProperties = false, MaxDepth = MaxDepth };

    /// <summary>Wraps a JSON element, detaching it from its owning document.</summary>
    /// <exception cref="ArgumentException">An object in <paramref name="element"/> names a property twice.</exception>
    public static DocumentBody From(JsonElement element)
    {
        if (FindDuplicate(element) is { } path)
        {
            throw new ArgumentException($"The document names the property at '{path}' more than once.", nameof(element));
        }

        return new DocumentBody(element.Clone());
    }

    /// <summary>Parses JSON text into a document body.</summary>
    /// <exception cref="JsonException">The text is not JSON, or an object in it names a property twice.</exception>
    public static DocumentBody Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, ParseOptions);
            return new DocumentBody(document.RootElement.Clone());
        }
        catch (InvalidOperationException ex)
        {
            // The parser reads property names as text to compare them, and answers a name holding half of a
            // surrogate pair with this instead of a JsonException.
            throw new JsonException("A property name carries half of a surrogate pair and cannot be read as text.", ex);
        }
    }

    private static string? FindDuplicate(JsonElement element, string path = "$")
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    // A name that cannot be read as text is not compared: FindUnstorable refuses it at intake.
                    if (!TryReadName(property, out var name))
                    {
                        continue;
                    }

                    var at = $"{path}.{name}";
                    if (!seen.Add(name))
                    {
                        return at;
                    }

                    if (FindDuplicate(property.Value, at) is { } nested)
                    {
                        return nested;
                    }
                }

                return null;

            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    if (FindDuplicate(item, $"{path}[{index++}]") is { } nested)
                    {
                        return nested;
                    }
                }

                return null;

            default:
                return null;
        }
    }

    /// <summary>
    /// Where the body first carries something intake refuses, and what it is — or <see langword="null"/> when it
    /// carries none. In a string value or a property name: the character U+0000, and half of a surrogate pair
    /// (<c>\ud800</c> with no low half after it) — JSON allows both as escapes, but PostgreSQL's <c>jsonb</c> holds
    /// neither. And nesting deeper than <see cref="MaxIntakeDepth"/>.
    /// </summary>
    public Unstorable? FindUnstorable() => FindUnstorable(Root, "$", 1);

    private static Unstorable? FindUnstorable(JsonElement element, string path, int depth)
    {
        if (element.ValueKind is JsonValueKind.Object or JsonValueKind.Array && depth > MaxIntakeDepth)
        {
            return new Unstorable(path, UnstorableReason.NestedTooDeep);
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                if (!TryReadString(element, out var text))
                {
                    return new Unstorable(path, UnstorableReason.UnpairedSurrogate);
                }

                return text.Contains('\0', StringComparison.Ordinal) ? new Unstorable(path, UnstorableReason.NulCharacter) : null;

            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (!TryReadName(property, out var name))
                    {
                        // The name cannot be written out, so the path stops at the object that holds it.
                        return new Unstorable($"a property name in {path}", UnstorableReason.UnpairedSurrogate);
                    }

                    // The path shows the character as the JSON escape, since written out it would be invisible.
                    if (name.Contains('\0', StringComparison.Ordinal))
                    {
                        return new Unstorable($"{path}.{name.Replace("\0", "\\u0000", StringComparison.Ordinal)}", UnstorableReason.NulCharacter);
                    }

                    if (FindUnstorable(property.Value, $"{path}.{name}", depth + 1) is { } nested)
                    {
                        return nested;
                    }
                }

                return null;

            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    if (FindUnstorable(item, $"{path}[{index++}]", depth + 1) is { } nested)
                    {
                        return nested;
                    }
                }

                return null;

            default:
                return null;
        }
    }

    // System.Text.Json validates the UTF-8 it reads but not the \uXXXX escapes: an escaped half pair parses, and
    // turning it into a string is where it is refused (InvalidOperationException). There is no way to ask ahead.
    private static bool TryReadString(JsonElement element, out string text)
    {
        try
        {
            text = element.GetString()!;
            return true;
        }
        catch (InvalidOperationException)
        {
            text = string.Empty;
            return false;
        }
    }

    private static bool TryReadName(JsonProperty property, out string name)
    {
        try
        {
            name = property.Name;
            return true;
        }
        catch (InvalidOperationException)
        {
            name = string.Empty;
            return false;
        }
    }

    /// <summary>Serializes the body back to its raw JSON text.</summary>
    public string ToJsonString() => Root.GetRawText();
}

/// <summary>Why intake refuses a document body.</summary>
public enum UnstorableReason
{
    /// <summary>The character U+0000.</summary>
    NulCharacter,

    /// <summary>Half of a surrogate pair with no other half beside it.</summary>
    UnpairedSurrogate,

    /// <summary>Objects and arrays nested deeper than <see cref="DocumentBody.MaxIntakeDepth"/>.</summary>
    NestedTooDeep,
}

/// <summary>Something in a document body that intake refuses.</summary>
/// <param name="Location">Where it is: a JSON path, or the object whose property name carries it.</param>
/// <param name="Reason">What it is.</param>
public readonly record struct Unstorable(string Location, UnstorableReason Reason);
