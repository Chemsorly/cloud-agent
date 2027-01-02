using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace CloudAgent.Chat;

/// <summary>
/// Colours for comments, texts, numbers and keywords. It doesn't really understand any language, but that is enough to read code
/// more easily, and it needs no JavaScript library.
/// </summary>
internal static partial class CodeColors
{
    /// <summary>Longer code is shown without colours.</summary>
    private const int Most = 50_000;

    private static readonly HashSet<string> Keywords = [.. """
        abstract and any as assert async await base bool boolean break byte case catch char checked class const constexpr continue
        crate decimal def default defer del delegate delete do double dyn elif else end enum event except explicit export extends
        extern False false final finally fixed float fn for foreach from func function global go goto if impl implements implicit
        import in init int interface internal is lambda let lock long loop match mod module move mut namespace new nil None none
        nonlocal not null object of operator or out override package params pass private protected pub public raise range readonly
        record ref required return sbyte sealed select self Self short static str string struct super switch template then this
        throw throws trait True true try type typedef typeof uint ulong undefined union unless unsafe unsigned use using val var
        virtual void volatile when where while with yield
        fi done esac echo exit set local
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)];

    private static readonly HashSet<string> SqlKeywords = new("""
        add all alter and as asc begin between by case check column commit constraint create cross default delete desc distinct drop
        else end exists foreign from full group having if in index inner insert into is join key left like limit not null offset on
        or order outer primary references returning right rollback select set table then union unique update values view when where
        with
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

    public static string ToHtml(string code, string? language)
    {
        var (pattern, keywords) = RulesOf(language);
        if (pattern is null || code.Length > Most)
            return WebUtility.HtmlEncode(code);

        var html = new StringBuilder();
        var last = 0;
        foreach (Match match in pattern.Matches(code))
        {
            var kind = match.Groups.Cast<Group>().Skip(1).FirstOrDefault(g => g.Success)?.Name;
            if (kind == "w")
                kind = keywords.Contains(match.Value) ? "k" : null;
            if (kind is null)
                continue;
            html.Append(WebUtility.HtmlEncode(code[last..match.Index]))
                .Append($"<i class=\"{kind}\">").Append(WebUtility.HtmlEncode(match.Value)).Append("</i>");
            last = match.Index + match.Length;
        }
        return html.Append(WebUtility.HtmlEncode(code[last..])).ToString();
    }

    /// <returns>No pattern for what has no colours.</returns>
    private static (Regex? Pattern, HashSet<string> Keywords) RulesOf(string? language) => language?.ToLowerInvariant() switch
    {
        null or "" or "text" or "txt" or "plain" or "console" or "output" or "md" or "markdown" => (null, Keywords),
        "html" or "xml" or "svg" or "csproj" or "xaml" or "razor" => (Markup(), Keywords),
        "sql" or "psql" or "postgresql" => (Dashes(), SqlKeywords),
        "lua" or "haskell" or "hs" => (Dashes(), Keywords),
        "py" or "python" or "sh" or "bash" or "shell" or "zsh" or "yaml" or "yml" or "toml" or "ini" or "rb" or "ruby" or "ps1"
            or "powershell" or "pwsh" or "dockerfile" or "docker" or "make" or "makefile" or "r" or "perl" or "conf" or "env" =>
            (Hashes(), Keywords),
        "css" or "scss" or "less" => (Slashes(), []),
        "diff" or "patch" => (Patch(), []),
        _ => (Slashes(), Keywords)
    };

    private const string Common =
        """|(?<s>"(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])*'|`(?:\\.|[^`\\])*`)|(?<n>\b\d[\w.]*\b)|(?<w>\b[A-Za-z_]\w*\b)""";

    [GeneratedRegex(@"(?<c>//[^\n]*|/\*[\s\S]*?(?:\*/|$))" + Common)]
    private static partial Regex Slashes();

    [GeneratedRegex(@"(?<c>(?<![\w$&{])\#[^\n]*)" + Common)]
    private static partial Regex Hashes();

    [GeneratedRegex(@"(?<c>--[^\n]*|/\*[\s\S]*?(?:\*/|$))" + Common)]
    private static partial Regex Dashes();

    [GeneratedRegex("""(?<c><!--[\s\S]*?(?:-->|$))|(?<k></?[\w:.-]+|/?>)|(?<s>"[^"\n]*")""")]
    private static partial Regex Markup();

    [GeneratedRegex(@"(?<a>^\+[^\n]*)|(?<d>^-[^\n]*)|(?<c>^@@[^\n]*)", RegexOptions.Multiline)]
    private static partial Regex Patch();
}
