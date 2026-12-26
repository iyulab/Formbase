using Formbase.Core.Primitives;

namespace Formbase.Core.Schema;

/// <summary>
/// The physical rendering of a repeated section, carried on the section's <see cref="TableSchema"/>:
/// which stream its rows are read from and how each row is cut out of a parent document. A table whose
/// schema carries one has no documents of its own — every reader of its raw head or stream reads the
/// parent's.
/// </summary>
/// <param name="ParentType">The form type whose documents hold the section — the stream the rows come from.</param>
/// <param name="SectionField">The key, in a parent document, of the array whose items are the rows.</param>
/// <param name="ParentKey">
/// Where in a parent document the value every row carries is read from (<see cref="SourceKeys"/>) — the parent's field named like the
/// relation's key field — or null when the parent declares no such field and each row carries the parent's
/// record identity instead (<see cref="Projection.ProjectionSystemColumns.RecordOf"/>).
/// </param>
/// <param name="RowKey">The key, in each row, that value is written under — the section's key field.</param>
/// <param name="ValueMember">
/// For a section of values — a checkbox group's chosen options, a list of tags — the member each item is
/// written under in its row: the one field the section declares beside its key field. Null when the section
/// declares more than that, and its items must be objects.
/// </param>
/// <param name="FormerParentKeys">The keys the parent's key field was sent under before (<see cref="FieldHint.FormerSourceKeys"/>), read where a document lacks <paramref name="ParentKey"/>.</param>
public sealed record SectionDef(FormTypeRef ParentType, string SectionField, string? ParentKey, string RowKey, string? ValueMember = null, IReadOnlyList<string>? FormerParentKeys = null)
{
    /// <summary>
    /// A section's key field is written into each row under its key, so it names a member to write, not a
    /// place to read from — a pointer has nowhere to write to. Held by the declaration (so a declaration
    /// that could never be read is refused when it is made) and again when the section is rendered.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="keyField"/> reads from a JSON Pointer, or by former keys.</exception>
    internal static void EnsureKeyFieldIsAMember(FormTypeRef section, FieldHint keyField)
    {
        if (keyField.SourceKey is { } sourceKey && SourceKeys.IsPointer(sourceKey))
        {
            throw new ArgumentException(
                $"'{section}' reads its key field '{keyField.Name}' from the JSON Pointer '{sourceKey}'. The key field of a " +
                "repeated section is written into each row under its key, so it must be a top-level member name.",
                nameof(keyField));
        }

        if (keyField.FormerSourceKeys is not null)
        {
            throw new ArgumentException(
                $"'{section}' gives its key field '{keyField.Name}' former source keys. The key field of a repeated section is written " +
                "into each row from the parent's document, so former keys belong on the parent's field.",
                nameof(keyField));
        }
    }

    /// <summary>
    /// The section a declaration gives <paramref name="section"/>'s rows: <paramref name="source"/> names
    /// where they come from, and <paramref name="section"/>'s own declaration names the key field they carry.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="section"/> does not declare the relation's key field.</exception>
    public static SectionDef From(SectionSource source, FormTypeHints section)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(section);

        var keyField = source.Relation.KeyField;
        var rowKey = section.Fields.FirstOrDefault(f => string.Equals(f.Name, keyField, StringComparison.Ordinal))
            ?? throw new ArgumentException(
                $"'{section.Type}' is a repeated section of '{source.Parent.Type}' joined on '{keyField}', which it does not declare.",
                nameof(section));
        EnsureKeyFieldIsAMember(section.Type, rowKey);

        var parentKey = source.Parent.Fields.FirstOrDefault(f => string.Equals(f.Name, keyField, StringComparison.Ordinal));

        // One field beside the key is what a section of values declares: each item is that field's value.
        // A field read from a pointer reads inside an object item, so it does not make the section one of values.
        var others = section.Fields.Where(f => !ReferenceEquals(f, rowKey)).ToList();
        var valueMember = others.Count == 1 && others[0] is { } value && !(value.SourceKey is { } valueKey && SourceKeys.IsPointer(valueKey))
            ? value.SourceKey ?? value.Name
            : null;

        return new SectionDef(
            source.Parent.Type,
            source.SectionField,
            parentKey is null ? null : parentKey.SourceKey ?? SourceKeys.ForMember(parentKey.Name),
            rowKey.SourceKey ?? rowKey.Name,
            valueMember,
            parentKey?.FormerSourceKeys);
    }
}
