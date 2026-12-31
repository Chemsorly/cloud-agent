using System.Net;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Renderers.Html.Inlines;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace CloudAgent.Chat;

/// <summary>
/// Markdown of an agent as HTML. An agent reads foreign pages, so its text is not to be trusted: HTML in it is shown as text, only
/// web addresses become links, and images from elsewhere are not loaded, because their address could carry something out.
/// </summary>
public static partial class SafeMarkdown
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml().UsePipeTables().UseAutoLinks().UseEmphasisExtras().UseTaskLists().Build();

    /// <returns>
    /// One piece of HTML for each paragraph, list, table and so on. While a text is being written only the last one changes.
    /// </returns>
    public static IReadOnlyList<string> ToHtml(string markdown, bool isDraft = false)
    {
        var document = Markdown.Parse(isDraft ? UnfinishedEnd().Replace(markdown, "") : markdown, Pipeline);
        return [.. document.Where(b => b is not LinkReferenceDefinitionGroup).Select(ToHtml)];
    }

    private static string ToHtml(Block block)
    {
        using var writer = new StringWriter();
        var renderer = new HtmlRenderer(writer);
        Pipeline.Setup(renderer);
        renderer.ObjectRenderers.ReplaceOrAdd<CodeBlockRenderer>(new Code());
        renderer.ObjectRenderers.ReplaceOrAdd<LinkInlineRenderer>(new Link());
        renderer.ObjectRenderers.ReplaceOrAdd<AutolinkInlineRenderer>(new PlainLink());
        renderer.Render(block);
        return writer.ToString();
    }

    private static bool IsWebAddress(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var address) && address.Scheme is "http" or "https" or "mailto";

    private static string Open(string url) =>
        $"<a href=\"{WebUtility.HtmlEncode(url)}\" target=\"_blank\" rel=\"noopener noreferrer\">";

    /// <summary>
    /// A line of only such characters can still become many things: a list, a line under a heading, a table. It would jump from one to
    /// the other while it is written.
    /// </summary>
    [GeneratedRegex(@"\n[ \t]*(?:[-=*_+#>|: `]+|\d+[.)]?)[ \t]*$")]
    private static partial Regex UnfinishedEnd();

    private sealed class Code : HtmlObjectRenderer<CodeBlock>
    {
        protected override void Write(HtmlRenderer renderer, CodeBlock block)
        {
            var language = (block as FencedCodeBlock)?.Info;
            renderer.Write("<div class=\"code\"><button type=\"button\" class=\"copy\" data-copy>Copy</button><pre><code>")
                .Write(CodeColors.ToHtml(block.Lines.ToString(), language))
                .Write("</code></pre></div>");
        }
    }

    private sealed class Link : HtmlObjectRenderer<LinkInline>
    {
        protected override void Write(HtmlRenderer renderer, LinkInline link)
        {
            if (!IsWebAddress(link.Url))
            {
                // Often the name of a file.
                renderer.Write("<span class=\"path\">").WriteChildren(link);
                renderer.Write("</span>");
                return;
            }
            renderer.Write(Open(link.Url!));
            if (link.IsImage)
                renderer.Write("Image: ");
            renderer.WriteChildren(link);
            renderer.Write("</a>");
        }
    }

    private sealed class PlainLink : HtmlObjectRenderer<AutolinkInline>
    {
        protected override void Write(HtmlRenderer renderer, AutolinkInline link)
        {
            var url = link.IsEmail ? $"mailto:{link.Url}" : link.Url;
            if (IsWebAddress(url))
                renderer.Write(Open(url)).WriteEscape(link.Url).Write("</a>");
            else
                renderer.WriteEscape(link.Url);
        }
    }
}
