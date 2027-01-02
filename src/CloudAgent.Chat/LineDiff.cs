namespace CloudAgent.Chat;

public enum LineChange { Same, Added, Removed }

/// <param name="Number">In the new file, or in the old one for a removed line. Null when the place in the file isn't known.</param>
public sealed record DiffLine(LineChange Change, int? Number, string Text);

/// <summary>Compares two texts line by line.</summary>
public static class LineDiff
{
    /// <summary>Comparing takes memory for old lines times new lines. Beyond that, all is shown as replaced.</summary>
    private const int MostPairs = 4_000_000;

    /// <param name="first">Number of the first line, when it is known.</param>
    public static IReadOnlyList<DiffLine> Of(string? oldText, string newText, int? first)
    {
        var (old, now) = (Lines(oldText), Lines(newText));
        var start = 0;
        while (start < old.Length && start < now.Length && old[start] == now[start])
            start++;
        var end = 0;
        while (end < old.Length - start && end < now.Length - start && old[^(end + 1)] == now[^(end + 1)])
            end++;

        var lines = new List<DiffLine>();
        void Add(LineChange change, int index, string text) => lines.Add(new DiffLine(change, first + index, text));

        for (var i = 0; i < start; i++)
            Add(LineChange.Same, i, now[i]);
        Compare(old.AsSpan(start, old.Length - start - end), now.AsSpan(start, now.Length - start - end), start, Add);
        for (var i = now.Length - end; i < now.Length; i++)
            Add(LineChange.Same, i, now[i]);
        return lines;
    }

    private static void Compare(ReadOnlySpan<string> old, ReadOnlySpan<string> now, int offset, Action<LineChange, int, string> add)
    {
        var common = (long)old.Length * now.Length <= MostPairs ? CommonLengths(old, now) : null;
        var (a, b) = (0, 0);
        while (a < old.Length || b < now.Length)
            if (common is not null && a < old.Length && b < now.Length && old[a] == now[b])
            {
                add(LineChange.Same, offset + b, now[b]);
                a++;
                b++;
            }
            else if (a < old.Length && (b == now.Length || common is null || common[a + 1, b] >= common[a, b + 1]))
                add(LineChange.Removed, offset + a, old[a++]);
            else
                add(LineChange.Added, offset + b, now[b++]);
    }

    /// <returns>For every pair of lines: the length of the longest common sequence of everything from there on.</returns>
    private static int[,] CommonLengths(ReadOnlySpan<string> old, ReadOnlySpan<string> now)
    {
        var common = new int[old.Length + 1, now.Length + 1];
        for (var i = old.Length - 1; i >= 0; i--)
            for (var j = now.Length - 1; j >= 0; j--)
                common[i, j] = old[i] == now[j] ? common[i + 1, j + 1] + 1 : Math.Max(common[i + 1, j], common[i, j + 1]);
        return common;
    }

    private static string[] Lines(string? text) =>
        string.IsNullOrEmpty(text) ? [] : text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
}
