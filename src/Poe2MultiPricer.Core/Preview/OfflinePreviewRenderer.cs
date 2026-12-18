using Poe2MultiPricer.Core.Catalog;
using Poe2MultiPricer.Core.Imaging;
using Poe2MultiPricer.Core.Models;
using Poe2MultiPricer.Core.Pricing;
using Poe2MultiPricer.Core.Recognition;
using Poe2MultiPricer.Core.Scan;

namespace Poe2MultiPricer.Core.Preview;

/// <summary>
/// Offline preview mode: accepts a local screenshot, local catalog, and local price fixture,
/// then renders annotated bounding boxes and price badges to an output PNG with zero network access.
/// </summary>
public static class OfflinePreviewRenderer
{
    public static async Task<(ScanResult Result, RawImage AnnotatedImage)> RenderAsync(
        RawImage inputImage,
        LoadedCatalog catalog,
        PriceSnapshot priceSnapshot,
        AppSettings settings,
        IOcrEngine? ocrEngine = null,
        PanelKind forcedPanel = PanelKind.Unknown)
    {
        var controller = new ScanController(
            new RitualRecognizer(),
            new ExpeditionRecognizer(ocrEngine ?? new NullOcrEngine()));

        var result = await controller.RunSingleScanAsync(
            inputImage,
            catalog,
            priceSnapshot,
            settings,
            forcedPanel,
            nowUtc: priceSnapshot.FetchedAtUtc).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Preview scan unexpectedly overlapped.");

        var annotated = new RawImage(inputImage.Width, inputImage.Height, (byte[])inputImage.Pixels.Clone());

        foreach (var badge in result.Badges)
        {
            var r = badge.LocalBounds;
            annotated.DrawRectOutline(r, 240, 198, 86, thickness: 2);

            var label = badge.DisplayText.ToUpperInvariant();
            var pillW = Math.Max(42, label.Length * 6 + 10);
            var pillH = 14;
            var px = result.DetectedPanel == PanelKind.ExpeditionRuneshape
                ? Math.Clamp(r.Right + 6, 0, Math.Max(0, annotated.Width - pillW))
                : Math.Clamp(r.X, 0, Math.Max(0, annotated.Width - pillW));
            var py = result.DetectedPanel == PanelKind.ExpeditionRuneshape
                ? Math.Clamp(r.Y + (r.Height - pillH) / 2, 0, Math.Max(0, annotated.Height - pillH))
                : Math.Clamp(r.Bottom - pillH, 0, Math.Max(0, annotated.Height - pillH));

            annotated.FillRect(new PixelRect(px, py, pillW, pillH), 20, 22, 28, 225);
            annotated.DrawRectOutline(new PixelRect(px, py, pillW, pillH), 240, 198, 86, thickness: 1);
            DrawTinyText(annotated, px + 5, py + 4, label, 250, 232, 165);
        }

        return (result, annotated);
    }

    private static void DrawTinyText(RawImage img, int x, int y, string text, byte r, byte g, byte b)
    {
        var cx = x;
        foreach (var ch in text)
        {
            if (Glyphs.TryGetValue(ch, out var rows))
            {
                for (var ry = 0; ry < rows.Length; ry++)
                {
                    var row = rows[ry];
                    for (var rx = 0; rx < row.Length; rx++)
                    {
                        if (row[rx] == '#')
                            img.SetPixel(cx + rx, y + ry, r, g, b, 255);
                    }
                }
            }
            cx += 6;
        }
    }

    private static readonly Dictionary<char, string[]> Glyphs = new()
    {
        ['0'] = new[] { "###", "# #", "# #", "# #", "###" },
        ['1'] = new[] { " # ", "## ", " # ", " # ", "###" },
        ['2'] = new[] { "###", "  #", "###", "#  ", "###" },
        ['3'] = new[] { "###", "  #", "###", "  #", "###" },
        ['4'] = new[] { "# #", "# #", "###", "  #", "  #" },
        ['5'] = new[] { "###", "#  ", "###", "  #", "###" },
        ['6'] = new[] { "###", "#  ", "###", "# #", "###" },
        ['7'] = new[] { "###", "  #", "  #", "  #", "  #" },
        ['8'] = new[] { "###", "# #", "###", "# #", "###" },
        ['9'] = new[] { "###", "# #", "###", "  #", "###" },
        ['.'] = new[] { "   ", "   ", "   ", "   ", " # " },
        ['*'] = new[] { "# #", " # ", "###", " # ", "# #" },
        ['D'] = new[] { "## ", "# #", "# #", "# #", "## " },
        ['I'] = new[] { "###", " # ", " # ", " # ", "###" },
        ['V'] = new[] { "# #", "# #", "# #", " # ", " # " },
        ['C'] = new[] { "###", "#  ", "#  ", "#  ", "###" },
        ['E'] = new[] { "###", "#  ", "## ", "#  ", "###" },
        ['X'] = new[] { "# #", " # ", " # ", " # ", "# #" },
        ['Σ'] = new[] { "###", "#  ", " # ", "#  ", "###" },
        [' '] = new[] { "   ", "   ", "   ", "   ", "   " },
    };
}
