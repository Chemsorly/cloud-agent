using CloudAgent.Contracts;

namespace CloudAgent.Chat.Tests;

public sealed class SafeMarkdownTests
{
    private static string Html(string markdown, bool isDraft = false) => string.Concat(SafeMarkdown.ToHtml(markdown, isDraft));

    [Theory]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("text <img src=x onerror=alert(1)> text")]
    [InlineData("[a](javascript:alert(1))")]
    [InlineData("[a]( JaVaScRiPt:alert(1))")]
    [InlineData("[a](data:text/html,<script>alert(1)</script>)")]
    [InlineData("<javascript:alert(1)>")]
    [InlineData("[a](https://example.com/\"onmouseover=\"alert(1))")]
    [InlineData("[a][b]\n\n[b]: javascript:alert(1)")]
    [InlineData("```html\n</code></pre><script>alert(1)</script>\n```")]
    [InlineData("```\"><script>alert(1)</script>\ncode\n```")]
    [InlineData("![a](https://example.com/pixel.png)")]
    [InlineData("[![a](https://example.com/pixel.png)](https://example.com)")]
    [InlineData("a | b\n--|--\n<script>alert(1)</script> | <b onclick=alert(1)>")]
    public void Nothing_can_run_or_load(string markdown)
    {
        var tags = System.Text.RegularExpressions.Regex.Matches(Html(markdown), "<[^>]*>").Select(m => m.Value).ToList();
        Assert.DoesNotContain(tags, t => t.StartsWith("<script") || t.StartsWith("<img") || t.StartsWith("<b "));
        Assert.DoesNotContain(tags, t => t.Contains("javascript:", StringComparison.OrdinalIgnoreCase) || t.Contains("data:"));
        Assert.DoesNotContain(tags, t => System.Text.RegularExpressions.Regex.IsMatch(t, "\\son\\w+\\s*="));
    }

    [Fact]
    public void Links_open_in_a_new_tab_and_files_are_no_links()
    {
        Assert.Contains("<a href=\"https://example.com\" target=\"_blank\" rel=\"noopener noreferrer\">here</a>", Html("[here](https://example.com)"));
        Assert.Contains("<span class=\"path\">report.md</span>", Html("[report.md](notes/report.md)"));
    }

    [Theory]
    [InlineData("A line\n-", "<p>A line</p>")]
    [InlineData("A line\n---", "<p>A line</p>")]
    [InlineData("A line\n1.", "<p>A line</p>")]
    [InlineData("A line\n``", "<p>A line</p>")]
    public void What_is_not_clear_yet_waits_while_a_text_is_written(string text, string expected) =>
        Assert.Equal(expected, Html(text, isDraft: true).Trim());

    [Fact]
    public void Only_the_last_piece_changes_while_a_text_is_written()
    {
        var text = "# Title\n\nFirst paragraph.\n\n```csharp\nvar a = 1;\n```\n\nLast";
        var (before, after) = (SafeMarkdown.ToHtml(text, true), SafeMarkdown.ToHtml(text + " words", true));
        Assert.Equal(before.SkipLast(1), after.Take(before.Count - 1));
        Assert.Equal(4, after.Count);
    }

    [Fact]
    public void A_picture_with_a_known_source_is_shown()
    {
        var id = Guid.Parse("6f1c1f0e-0a57-4b51-9a33-0d5f5a3f7a01");
        var address = Routes.For(Routes.File, id);
        var html = string.Concat(SafeMarkdown.ToHtml("![plot](plot.png)", false, [new Picture(id, "plot.png")]));
        Assert.Contains(
            $"<a href=\"{address}\" target=\"_blank\" rel=\"noopener noreferrer\">" +
            $"<img class=\"picture\" src=\"{address}\" alt=\"plot\" loading=\"lazy\"></a>", html);
    }

    [Fact]
    public void An_unknown_or_web_picture_stays_as_it_was()
    {
        var id = Guid.NewGuid();
        var unknown = string.Concat(SafeMarkdown.ToHtml("![plot](other.png)", false, [new Picture(id, "plot.png")]));
        Assert.DoesNotContain("<img", unknown);
        Assert.Contains("<span class=\"path\">plot</span>", unknown);

        var web = string.Concat(SafeMarkdown.ToHtml(
            "![plot](https://example.com/plot.png)", false, [new Picture(id, "https://example.com/plot.png")]));
        Assert.DoesNotContain("<img", web);
        Assert.Contains("href=\"https://example.com/plot.png\"", web);
    }

    [Fact]
    public void Quotes_in_the_text_of_a_picture_cannot_leave_the_alt()
    {
        var id = Guid.NewGuid();
        var html = string.Concat(SafeMarkdown.ToHtml("![a \" onerror=\"alert(1)](plot.png)", false, [new Picture(id, "plot.png")]));
        Assert.Contains("alt=\"a &quot; onerror=&quot;alert(1)\"", html);
        Assert.DoesNotContain("\" onerror=", html);
    }

    [Fact]
    public void A_picture_inside_another_link_is_only_the_image()
    {
        var id = Guid.NewGuid();
        var html = string.Concat(SafeMarkdown.ToHtml(
            "[![plot](plot.png)](https://example.com)", false, [new Picture(id, "plot.png")]));
        Assert.True(System.Text.RegularExpressions.Regex.Matches(html, "<a ").Count == 1, html);
        Assert.Contains("<img class=\"picture\"", html);
        Assert.Contains("href=\"https://example.com\"", html);

        var unresolved = string.Concat(SafeMarkdown.ToHtml("![x]()", false, [new Picture(id)]));
        Assert.DoesNotContain("<img", unresolved);
    }

    [Fact]
    public void Code_gets_colours()
    {
        var html = Html("```csharp\n// if\nreturn \"if\"; // 1\n```");
        Assert.Contains("<i class=\"c\">// if</i>", html);
        Assert.Contains("<i class=\"k\">return</i> <i class=\"s\">&quot;if&quot;</i>;", html);
    }
}
