using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using CloudAgent.Contracts;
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
    public static IReadOnlyList<string> ToHtml(string markdown, bool isDraft = false, IReadOnlyList<Picture>? pictures = null)
    {
        var document = Markdown.Parse(isDraft ? UnfinishedEnd().Replace(markdown, "") : markdown, Pipeline);
        return [.. document.Where(b => b is not LinkReferenceDefinitionGroup).Select(b => ToHtml(b, pictures))];
    }

    private static string ToHtml(Block block, IReadOnlyList<Picture>? pictures)
    {
        using var writer = new StringWriter();
        var renderer = new HtmlRenderer(writer);
        Pipeline.Setup(renderer);
        renderer.ObjectRenderers.ReplaceOrAdd<CodeBlockRenderer>(new Code());
        renderer.ObjectRenderers.ReplaceOrAdd<LinkInlineRenderer>(new Link(pictures));
        renderer.ObjectRenderers.ReplaceOrAdd<AutolinkInlineRenderer>(new PlainLink());
        renderer.Render(block);
        return writer.ToString();
    }

    private static string TextOf(LinkInline link)
    {
        var text = new StringBuilder();
        AppendChildren(link);
        return text.ToString();

        void AppendChildren(ContainerInline container)
        {
            for (var child = container.FirstChild; child is not null; child = child.NextSibling)
            {
                switch (child)
                {
                    case LiteralInline literal:
                        text.Append(literal.Content);
                        break;
                    case CodeInline code:
                        text.Append(code.Content);
                        break;
                    case AutolinkInline auto:
                        text.Append(auto.Url);
                        break;
                    case ContainerInline nested:
                        AppendChildren(nested);
                        break;
                }
            }
        }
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
        private readonly IReadOnlyList<Picture>? _pictures;
        private int _inside;

        public Link(IReadOnlyList<Picture>? pictures) => _pictures = pictures;

        protected override void Write(HtmlRenderer renderer, LinkInline link)
        {
            if (link.IsImage && !IsWebAddress(link.Url) && PictureOf(link.Url) is { } picture)
            {
                var address = Routes.For(Routes.File, picture.File);
                var image = $"<img class=\"picture\" src=\"{address}\" alt=\"{WebUtility.HtmlEncode(TextOf(link))}\" loading=\"lazy\">";
                renderer.Write(_inside > 0
                    ? image
                    : $"<a href=\"{address}\" target=\"_blank\" rel=\"noopener noreferrer\">{image}</a>");
                return;
            }
            if (!IsWebAddress(link.Url))
            {
                // Often the name of a file.
                renderer.Write("<span class=\"path\">");
                WriteChildren(renderer, link);
                renderer.Write("</span>");
                return;
            }
            renderer.Write(Open(link.Url!));
            if (link.IsImage)
                renderer.Write("Image: ");
            WriteChildren(renderer, link);
            renderer.Write("</a>");
        }

        private void WriteChildren(HtmlRenderer renderer, LinkInline link)
        {
            _inside++;
            try
            {
                renderer.WriteChildren(link);
            }
            finally
            {
                _inside--;
            }
        }

        private Picture? PictureOf(string? url) =>
            url is { Length: > 0 } && _pictures is not null
                ? _pictures.FirstOrDefault(p => p.Source is not null && p.Source == url)
                : null;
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
