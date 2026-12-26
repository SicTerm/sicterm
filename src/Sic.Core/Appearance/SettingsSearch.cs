namespace Sic.Core.Appearance;

/// <summary>One searchable setting control registered while building Settings pages.</summary>
public sealed record SettingsEntry(string CategoryId, string Header, string? Description = null, string? Keywords = null, string? FoldKey = null);

/// <summary>
/// Simple, zero-allocation-friendly substring and multi-token search across Settings entries.
/// Matches against each entry's header, description, keywords and category label, ranking exact/header hits first.
/// </summary>
public static class SettingsSearch
{
    public static IReadOnlyList<SettingsEntry> Match(IEnumerable<SettingsEntry> entries, string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        var tokens = query.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return [];
        var scored = new List<(SettingsEntry Entry, int Score, int Order)>();
        var order = 0;
        foreach (var entry in entries)
        {
            var category = SettingsTabs.Label(entry.CategoryId);
            var score = Score(entry, category, tokens);
            if (score > 0) scored.Add((entry, score, order));
            order++;
        }
        return scored.OrderByDescending(item => item.Score).ThenBy(item => item.Order).Select(item => item.Entry).ToList();
    }

    private static int Score(SettingsEntry entry, string category, string[] tokens)
    {
        var total = 0;
        foreach (var token in tokens)
        {
            if (entry.Header.StartsWith(token, StringComparison.OrdinalIgnoreCase)) total += 100;
            else if (entry.Header.Contains(token, StringComparison.OrdinalIgnoreCase)) total += 60;
            else if (category.Contains(token, StringComparison.OrdinalIgnoreCase)) total += 35;
            else if (entry.Keywords is { Length: > 0 } keywords && keywords.Contains(token, StringComparison.OrdinalIgnoreCase)) total += 30;
            else if (entry.Description is { Length: > 0 } description && description.Contains(token, StringComparison.OrdinalIgnoreCase)) total += 15;
            else return 0;
        }
        return total;
    }
}
