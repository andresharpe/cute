using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Spectre.Console;
using StbImageSharp;

namespace Cute.Services.Markdown.Console.Renderers;

public partial class AnsiRenderer
{
    private const string CannotDownloadMessage = "Cannot download image";
    private readonly HttpClient _client = new();

    private void WriteInlineLink(LinkInline link)
    {
        var label = link.Label; // ?? link.Descendants().FirstOrDefault()?.ToString();
        var url = link.Url;

        if (label is null)
        {
            // Label may be contain a series of sub items, with different formats.
            var writer = new StringWriter();
            var subRenderer = new AnsiRendererBuilder()
                .InheritSettings(_console)
                .RedirectOutput(writer)
                .Build();

            subRenderer.WriteInlines(link.Descendants<Inline>());
            label = AnsiConsoleToTextOnly(writer.ToString()).Trim();
        }

        if (label is null && url is null)
        {
            // I'm not sure this is possible.
            // Without a label and uri there is nothing to show.
            return;
        }

        // TODO: Temp fix.  Requires more thought.
        label ??= "link label missing";
        url ??= "link uri missing";

        if (link.IsImage)
        {
            WriteInlineImageLink(label, url);
        }
        else
        {
            WriteInlineTextLink(label, url);
        }
    }

    private void WriteAutoInlineLink(AutolinkInline link)
    {
        // Auto links use the url as the label.
        // Source: https://spec.commonmark.org/0.30/#autolinks
        var label = link.Url;
        var url = label;

        WriteInlineTextLink(label, url);
    }

    private void WriteInlineTextLink(string label, string url)
    {
        _console.Markup($"[{_accentColor2} italic link={url}]{label.EscapeMarkup()}[/]");
    }

    private void WriteInlineImageLink(string label, string url)
    {
        try
        {
            var data = File.Exists(url)
                ? File.ReadAllBytes(url)
                : _client.GetByteArrayAsync(url).Result;

            _console.Write(ToCanvas(ImageResult.FromMemory(data, ColorComponents.RedGreenBlueAlpha)));
        }
        catch
        {
            WriteInlineLinkFallback(label, url);
        }
    }

    // Nearest-neighbour downscale to the console width, so a huge image doesn't build a huge canvas.
    private Canvas ToCanvas(ImageResult image)
    {
        var scale = Math.Max(1.0, (double)image.Width / Math.Max(1, _console.Profile.Width / 2));
        var canvas = new Canvas(Math.Max(1, (int)(image.Width / scale)), Math.Max(1, (int)(image.Height / scale)));

        for (var y = 0; y < canvas.Height; y++)
        {
            for (var x = 0; x < canvas.Width; x++)
            {
                var i = ((int)(y * scale) * image.Width + (int)(x * scale)) * 4;

                if (image.Data[i + 3] > 0) // leave transparent pixels as console background
                {
                    canvas.SetPixel(x, y, new Color(image.Data[i], image.Data[i + 1], image.Data[i + 2]));
                }
            }
        }

        return canvas;
    }

    private void WriteInlineLinkFallback(string label, string uri)
    {
        var exceptionMessage = $"Cannot create image link from uri: {uri}.  Falling back to plain text.";
        var fallbackMarkup = new Markup($"[{_accentColor} italic]{label.EscapeMarkup()}[/]");
        ThrowOrFallbackToPlainText(exceptionMessage, fallbackMarkup);
    }

    private void WriteLinkReferenceDefinitionBlock(LinkReferenceDefinitionGroup linkBlock)
    {
        foreach (var item in linkBlock)
        {
            if (item is LinkReferenceDefinition linkReference)
            {
                var escapedTitle = linkReference.Label.EscapeMarkup();
                _console.Markup($"[link={linkReference.Url}]{escapedTitle}[/]");
                continue;
            }

            // We shouldn't be able to get here.
            ThrowOrFallbackToPlainText(item);
        }
    }
}