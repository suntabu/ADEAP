using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace AdeapEditor.Desktop;

internal sealed record DeliveryCase(string Id, string Label, bool Failed);

internal sealed record DeliveryComparison(bool Paired, string Summary, JsonElement Left, JsonElement Right,
    IReadOnlyList<DeliveryCase> Cases)
{
    // Use IDs from the rescored deliveries. The current test set can have entirely different questions.
    public static DeliveryComparison From(JsonElement data, string summary)
    {
        bool paired = data.TryGetProperty("baseline", out var left);
        var right = data.GetProperty("candidate");
        var expected = new Dictionary<string, object>();
        var cases = new List<DeliveryCase>();
        static string Verdict(string key) => L10n.T("Localization.Adeap.Dev" + key);
        foreach (var row in right.EnumerateObject())
        {
            if (row.Value.ValueKind != JsonValueKind.Object || !row.Value.TryGetProperty("verdict", out var result))
                return Unavailable();
            string after = result.GetString()!;
            string label = Verdict(after);
            bool failed = after == "fail";
            if (paired)
            {
                if (!left.TryGetProperty(row.Name, out var other) || other.ValueKind != JsonValueKind.Object ||
                    !other.TryGetProperty("verdict", out var previous)) return Unavailable();
                string before = previous.GetString()!;
                failed |= before == "fail";
                label = Verdict(before) + " → " + label;
            }
            else
            {
                if (!row.Value.TryGetProperty("input", out var input) ||
                    !row.Value.TryGetProperty("expected", out var answer)) return Unavailable();
                expected.Add(row.Name, new { input, expected = answer });
            }
            cases.Add(new(row.Name, row.Name + "   ·   " + label, failed));
        }
        if (paired && left.EnumerateObject().Count() != cases.Count) return Unavailable();
        if (!paired) left = JsonSerializer.SerializeToElement(expected);
        return new(paired, summary, left, right, cases);

        DeliveryComparison Unavailable() => new(paired, L10n.T("Localization.Adeap.DevNoDeliveryComparison"),
            paired ? left : JsonSerializer.SerializeToElement(new { }), right, []);
    }

    public (string Left, string Right) Render(string? id)
    {
        string Format(JsonElement side) =>
            new SnapshotComparisonItem("", "", "", id == null ? side : side.GetProperty(id)).ReadText(false);
        return (Format(Left), Format(Right));
    }
}
