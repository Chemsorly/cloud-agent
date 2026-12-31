using System.Text;

namespace CloudAgent.Runner;

/// <summary>Splits a command as a shell would, as far as people write it into a settings page: spaces and quotes.</summary>
internal static class CommandLine
{
    public static IReadOnlyList<string> Split(string line)
    {
        var (parts, part, quote) = (new List<string>(), new StringBuilder(), '\0');
        // Quotes with nothing in them are an argument too.
        var isPart = false;
        foreach (var c in line)
            switch (c)
            {
                case '"' or '\'' when quote == '\0':
                    (quote, isPart) = (c, true);
                    break;
                case var _ when c == quote:
                    quote = '\0';
                    break;
                case var _ when char.IsWhiteSpace(c) && quote == '\0':
                    if (isPart)
                        parts.Add(part.ToString());
                    part.Clear();
                    isPart = false;
                    break;
                default:
                    part.Append(c);
                    isPart = true;
                    break;
            }
        if (isPart)
            parts.Add(part.ToString());
        return parts;
    }
}
