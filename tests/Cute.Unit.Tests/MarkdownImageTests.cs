using Cute.Services.Markdown;
using FluentAssertions;

namespace Cute.Unit.Tests;

public class MarkdownImageTests
{
    // 2x2 PNG (red, transparent / transparent, blue)
    private const string TinyPng =
        "iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAYAAABytg0kAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAASSURBVBhXY/jPwPCfAQH+/wcAIfAD/Vbe47UAAAAASUVORK5CYII=";

    // 200x100 solid green PNG, wider than the 80-column redirected console allows (80 / PixelWidth 2 = 40 px)
    private const string WidePng =
        "iVBORw0KGgoAAAANSUhEUgAAAMgAAABkCAYAAADDhn8LAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAADzSURBVHhe7cihEYBAAASxL53OwXFi5zuIiMk5z3mBiwQwCWASwCSASQCTACYBTAKYBDAJYBLAJIBJAJMAJgFMApgEMAlgEsAkgEkAkwAmAUwCmAQwCWASwCSASQCTACYBTAKYBDAJYBLAJIBJAJMAJgFMApgEMAlgEsAkgEkAkwAmAUwCmAQwCWASwCSASQCTACYBTAKYBDAJYBLAJIBJAJMAJgFMApgEMAlgEsAkgEkAkwAmAUwCmAQwCWASwCSASQCTACYBTAKYBDAJYBLAJIBJAJMAJgFMApgEMAlgEsAkgEkAkwAmAUwCmAQwCWASwO8DwlTorbAbcU0AAAAASUVORK5CYII=";

    // Empty alt text: rendering alt text reads System.Console.CursorLeft, which throws without a real console.
    // With no colours in a redirected writer, each canvas row is pixels x PixelWidth(2) spaces.
    [Theory]
    [InlineData(TinyPng, 2, 2)]    // decodes -> 2x2 canvas
    [InlineData(WidePng, 20, 40)]  // downscaled to fit the console -> 40x20 canvas
    [InlineData(null, 0, 0)]       // not an image -> text fallback, no canvas
    public void ImageLink_RendersCanvasOrFallsBack(string? pngBase64, int expectedRows, int expectedPixelWidth)
    {
        var path = Path.Combine(AppContext.BaseDirectory, $"md-image-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, pngBase64 is null ? "not an image"u8.ToArray() : Convert.FromBase64String(pngBase64));

        try
        {
            var writer = new StringWriter();
            MarkdownConsole.Write($"![](<{path.Replace('\\', '/')}>)", writer);

            var canvasRows = writer.ToString().Split('\n')
                .Select(line => line.TrimEnd('\r'))
                .Where(line => line.Length > 0 && line.Trim().Length == 0)
                .ToList();

            canvasRows.Should().Equal(Enumerable.Repeat(new string(' ', expectedPixelWidth * 2), expectedRows));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
