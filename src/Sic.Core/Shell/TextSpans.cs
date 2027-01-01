using System.Text;

namespace Sic.Core.Shell;

/// <summary>Places in a text, all of them found in it as it was before any was hidden.</summary>
internal static class TextSpans
{
    /// <summary>
    /// <paramref name="text"/> with one <paramref name="mark"/> in the place of all that share characters or touch, so that nothing of any is left between them, and how many values there were: those
    /// that share characters are one, those that only touch are not.
    /// </summary>
    public static (string Text, int Count) Replace(string text, List<(int Start, int End)> places, string mark)
    {
        if (places.Count == 0) return (text, 0);
        places.Sort();
        var kept = new StringBuilder(text.Length);
        var (from, count) = (0, 1);
        var (start, end) = places[0];
        foreach (var next in places)
        {
            if (next.Start >= end) count++;
            if (next.Start <= end) { end = Math.Max(end, next.End); continue; }
            kept.Append(text, from, start - from).Append(mark);
            from = end;
            (start, end) = next;
        }
        kept.Append(text, from, start - from).Append(mark);
        return (kept.Append(text, end, text.Length - end).ToString(), count);
    }
}
