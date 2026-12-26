using System.Text.Json;
using Formbase.Core.Primitives;
using Formbase.Core.Schema;

namespace Formbase.Core.Projection;

/// <summary>
/// Counts, over the records one run reads, the fields no column of the shape reads. What is read is worked out once from the shape:
/// each column's source key, the arrays its repeated sections are cut from (a section's own table answers for what is in the rows), and, in a
/// section, the key written into each row. An object only some of whose members are read is looked into; a value a
/// column reads whole, and an array, is not.
/// </summary>
/// <param name="read">What the shape reads, from <see cref="ReadBy"/>.</param>
internal sealed class UndeclaredFields(UndeclaredFields.Node read)
{
    /// <summary>
    /// The most distinct fields a run names. Documents whose member names are values (a map keyed by lot number) have no end of them;
    /// past this the run says it named only some (<see cref="Truncated"/>).
    /// </summary>
    public const int MaxFields = 100;

    private readonly Dictionary<string, (int Count, DocumentId First)> _found = new(StringComparer.Ordinal);

    public bool Truncated { get; private set; }

    /// <summary>The fields found, the most carried first.</summary>
    public IReadOnlyList<UndeclaredField> Found =>
        [.. _found.Select(f => new UndeclaredField(f.Key, f.Value.Count, f.Value.First))
            .OrderByDescending(f => f.Count).ThenBy(f => f.SourceKey, StringComparer.Ordinal)];

    /// <summary>What <paramref name="schema"/> reads of a document (or of a section's row), by member name.</summary>
    public static Node ReadBy(TableSchema schema)
    {
        var root = new Node();
        foreach (var column in schema.Columns)
        {
            foreach (var key in column.ExtractionKeys)
            {
                root.Add(key);
            }
        }

        foreach (var relation in schema.Relations ?? [])
        {
            if (relation.SectionField is { } section)
            {
                root.Member(section).Whole = true;
            }
        }

        if (schema.Section is { } cut)
        {
            root.Member(cut.RowKey).Whole = true;
        }

        return root;
    }

    /// <summary>Counts what one record's document, or one row of it, carries unread.</summary>
    public void Count(JsonElement record, DocumentId document) => Count(record, read, path: null, document);

    private void Count(JsonElement element, Node node, string? path, DocumentId document)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (node.Members?.TryGetValue(property.Name, out var member) == true)
            {
                if (!member.Whole)
                {
                    Count(property.Value, member, (path ?? string.Empty) + "/" + SourceKeys.Escape(property.Name), document);
                }

                continue;
            }

            var key = path is null ? SourceKeys.ForMember(property.Name) : path + "/" + SourceKeys.Escape(property.Name);
            if (_found.TryGetValue(key, out var seen))
            {
                _found[key] = seen with { Count = seen.Count + 1 };
            }
            else if (_found.Count < MaxFields)
            {
                _found[key] = (1, document);
            }
            else
            {
                Truncated = true;
            }
        }
    }

    /// <summary>A member some column reads, whole or only in part.</summary>
    internal sealed class Node
    {
        public Dictionary<string, Node>? Members { get; private set; }

        /// <summary>Read as one value, so nothing in it is unread.</summary>
        public bool Whole { get; set; }

        public Node Member(string name)
        {
            Members ??= new Dictionary<string, Node>(StringComparer.Ordinal);
            return Members.TryGetValue(name, out var member) ? member : Members[name] = new Node();
        }

        public void Add(string sourceKey)
        {
            var node = this;
            foreach (var name in SourceKeys.Members(sourceKey))
            {
                node = node.Member(name);
            }

            node.Whole = true;
        }
    }
}
