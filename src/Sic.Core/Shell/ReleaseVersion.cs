using System.Numerics;

namespace Sic.Core.Shell;

/// <summary>Versions in the order of their releases (semantic versioning): 0.9.9 before 0.9.10, a pre-release before its release, and what follows a + of no matter.</summary>
public static class ReleaseVersion
{
    /// <summary>Below zero when <paramref name="one"/> comes before <paramref name="other"/>, above when after; null when either is no version.</summary>
    public static int? Compare(string? one, string? other)
    {
        if (Read(one) is not var (numbers, labels) || Read(other) is not var (otherNumbers, otherLabels)) return null;
        for (var i = 0; i < numbers.Length; i++) if (numbers[i].CompareTo(otherNumbers[i]) is var order and not 0) return order;
        if (labels.Length == 0 || otherLabels.Length == 0) return otherLabels.Length.CompareTo(labels.Length);
        for (var i = 0; i < Math.Min(labels.Length, otherLabels.Length); i++) if (Label(labels[i], otherLabels[i]) is var order and not 0) return order;
        return labels.Length.CompareTo(otherLabels.Length);
    }

    private static (BigInteger[] Numbers, string[] Labels)? Read(string? version)
    {
        if (version is not { Length: > 0 and <= 128 }) return null;
        var core = version.Split('+', 2)[0].Split('-', 2);
        var parts = core[0].Split('.');
        if (parts.Length != 3 || !parts.All(IsNumber)) return null;
        string[] labels = core.Length == 1 ? [] : core[1].Split('.');
        return labels.All(label => label.Length > 0) ? (parts.Select(Number).ToArray(), labels) : null;
    }

    /// <summary>A number comes before a word, numbers by their size, words by their characters.</summary>
    private static int Label(string one, string other) => (IsNumber(one), IsNumber(other)) switch
    {
        (true, true) => Number(one).CompareTo(Number(other)),
        (true, false) => -1,
        (false, true) => 1,
        _ => string.CompareOrdinal(one, other)
    };

    private static bool IsNumber(string text) => text.Length > 0 && text.All(char.IsAsciiDigit);
    private static BigInteger Number(string text) => BigInteger.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
}
