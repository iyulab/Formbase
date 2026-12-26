using Formbase.Core.Primitives;

namespace Formbase.Core.Schema;

/// <summary>
/// A declared field for a form type — the input to hint-based schema proposal, and the unit an
/// input adapter (M3L, a form builder, manual registration) produces. Beyond the minimal
/// name/type/nullability it carries the measured declaration axes (design 2026-07-23, adopted
/// §3.12-①): <paramref name="SourceKey"/> splits the raw extraction key (identity) from the
/// projected <paramref name="Name"/> (display), and <paramref name="Binding"/> +
/// <paramref name="Target"/> record the time-binding of a bound value. <paramref name="BusinessName"/>
/// is the name a person reads the field by («로트 번호» for <c>lot_no</c>) — ODCS v3.1's
/// <c>businessName</c> beside the machine names. It is declaration only: it never reaches the projected
/// table, so changing it rebuilds nothing. <paramref name="Derivation"/> makes the field a computed one:
/// the column holds a value computed at projection time from the one the source key reads
/// (<see cref="FieldDerivation"/>) — the field's type must be what the derivation computes, and its binding
/// stored. Defaults reproduce the pre-vocabulary behavior: a stored field whose name is its own extraction key.
/// <para>
/// <paramref name="Binding"/> is <see langword="null"/> when the declaration does not say. The field is then
/// materialized as a stored value, exactly as a declared <see cref="FieldBinding.Stored"/> one — but the declaration
/// keeps the difference between a value that was chosen to be the document's own and one nobody has decided
/// (<see cref="BindingState"/>; Formology 0.1, rules 6 and 7).
/// </para>
/// </summary>
public sealed record FieldHint(
    string Name,
    ColumnType Type,
    bool Nullable = true,
    string? SourceKey = null,
    FieldBinding? Binding = null,
    EntityRef? Target = null,
    string? BusinessName = null,
    FieldDerivation? Derivation = null,
    IReadOnlyList<string>? FormerSourceKeys = null,
    bool NumberAsText = false)
{
    public FieldDerivation? Derivation { get; init; } = FieldDerivation.Checked(Derivation, Name, Type, Binding ?? FieldBinding.Stored);

    /// <summary>
    /// Where in a document the field is read from, when it differs from <see cref="Name"/> — a top-level
    /// member name, or a JSON Pointer such as <c>/commit/collection</c> (<see cref="SourceKeys"/>).
    /// </summary>
    /// <exception cref="ArgumentException">The key is given but blank, or not a valid JSON Pointer.</exception>
    public string? SourceKey { get; init => field = SourceKeys.Checked(value, nameof(SourceKey)); } = SourceKeys.Checked(SourceKey, nameof(SourceKey));

    /// <summary>
    /// The keys the same field was sent under before, tried in order in a document that does not carry the current one
    /// — the field stays one column when its sender renames it. Null when there are none.
    /// </summary>
    /// <exception cref="ArgumentException">A key is blank, a malformed JSON Pointer, or named twice, the current one included.</exception>
    public IReadOnlyList<string>? FormerSourceKeys { get; init => field = SourceKeys.CheckedFormer(value, current: null, nameof(FormerSourceKeys)); } =
        SourceKeys.CheckedFormer(FormerSourceKeys, SourceKey ?? SourceKeys.ForMember(Name), nameof(FormerSourceKeys));

    /// <summary>
    /// Whether the field also reads a number written as text (<c>"21.5"</c>), as a JSON number is written: no spaces, no thousands
    /// separators, a point for the decimal. Anything else a string holds stays unread, and is reported.
    /// </summary>
    /// <exception cref="ArgumentException">The field is not an integer or a decimal, or is computed.</exception>
    public bool NumberAsText { get; init; } = ExactNumber.CheckedAsText(NumberAsText, Name, Type, Derivation);

    /// <summary>The name a person reads the field by, when one is declared.</summary>
    /// <exception cref="ArgumentException">The name is given but blank.</exception>
    public string? BusinessName { get; init => field = Checked(value); } = Checked(BusinessName);

    private static string? Checked(string? businessName) =>
        businessName is not null && string.IsNullOrWhiteSpace(businessName)
            ? throw new ArgumentException("A business name, when given, must not be blank.", nameof(businessName))
            : businessName;
}
