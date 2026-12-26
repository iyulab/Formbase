using System.Globalization;
using System.Text.Json;

namespace Formbase.Benchmarks;

/// <summary>
/// Inspection reports as a sender would write them, the same ones every run. The form changes three times: from the second
/// quarter somebody wants the operator, which the documents carried all along; from the third the sender writes
/// <c>quantity</c> where it wrote <c>qty</c>; in the last the temperature is a number where it was typed as text.
/// </summary>
internal static class Reports
{
    public static int Era(int i, int total) => (int)((long)i * 4 / total);

    public static string Lot(int i) => $"L-{i:D7}";

    public static int IndexOf(string lot) => int.Parse(lot.AsSpan(2), CultureInfo.InvariantCulture);

    public static string Operator(int i) => $"op-{Mix(i, 1) % 40:D2}";

    public static long Quantity(int i) => 1 + (Mix(i, 2) % 500);

    /// <summary>What the thermometer read, or null where the sender typed <c>n/a</c> — only possible while it was text.</summary>
    public static decimal? Temperature(int i, int era) =>
        era < 3 && Mix(i, 3) % 50 == 0 ? null : 15m + (Mix(i, 4) % 200 / 10m);

    public static string Json(int i, int era)
    {
        var temperature = Temperature(i, era);
        var written = temperature?.ToString("0.0", CultureInfo.InvariantCulture);
        return $$"""
            {"lot":"{{Lot(i)}}","product":"P-{{Mix(i, 5) % 5000:D4}}","line":"line-{{Mix(i, 6) % 8}}","inspectedOn":"2026-{{1 + (Mix(i, 7) % 12):D2}}-{{1 + (Mix(i, 8) % 28):D2}}","operator":"{{Operator(i)}}","{{(era < 2 ? "qty" : "quantity")}}":{{Quantity(i)}},"result":"{{(Mix(i, 9) % 20 == 0 ? "fail" : "pass")}}","temperature":{{(era < 3 ? $"\"{written ?? "n/a"}\"" : written)}},"note":"checked against drawing {{Mix(i, 10) % 900}}, no remarks"}
            """;
    }

    /// <summary>The field as an application's own insert code reads it: its text, or null when the document has none.</summary>
    public static string? Text(JsonElement report, string name) =>
        report.TryGetProperty(name, out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText()
            : null;

    private static int Mix(int i, int salt)
    {
        var x = unchecked(((uint)i * 2654435761u) ^ ((uint)salt * 40503u * 65537u));
        x ^= x >> 15;
        x = unchecked(x * 2246822519u);
        x ^= x >> 13;
        return (int)(x & 0x3fffffff);
    }
}
