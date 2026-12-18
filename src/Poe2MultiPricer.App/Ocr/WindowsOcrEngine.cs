using System.Runtime.InteropServices.WindowsRuntime;
using Poe2MultiPricer.Core.Imaging;
using Poe2MultiPricer.Core.Models;
using Poe2MultiPricer.Core.Recognition;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace Poe2MultiPricer.App.Ocr;

/// <summary>
/// Built-in local Windows.Media.Ocr implementation.
/// Zero external NuGet dependencies and zero network calls.
/// </summary>
public sealed class WindowsOcrEngine : IOcrEngine
{
    private readonly OcrEngine? _engine;

    public bool IsAvailable => _engine is not null;

    public WindowsOcrEngine()
    {
        try
        {
            _engine = OcrEngine.TryCreateFromUserProfileLanguages()
                ?? OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en-US"));
        }
        catch
        {
            _engine = null;
        }
    }

    public async Task<IReadOnlyList<Core.Recognition.OcrLine>> RecognizeLinesAsync(RawImage image, CancellationToken cancellationToken = default)
    {
        if (_engine is null)
            return Array.Empty<Core.Recognition.OcrLine>();

        var buffer = image.Pixels.AsBuffer();
        using var softwareBitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, image.Width, image.Height, BitmapAlphaMode.Premultiplied);
        softwareBitmap.CopyFromBuffer(buffer);

        var ocrResult = await _engine.RecognizeAsync(softwareBitmap).AsTask(cancellationToken).ConfigureAwait(false);
        var lines = new List<Core.Recognition.OcrLine>(ocrResult.Lines.Count);

        foreach (var line in ocrResult.Lines)
        {
            if (line.Words.Count == 0) continue;
            var minX = line.Words.Min(w => w.BoundingRect.X);
            var minY = line.Words.Min(w => w.BoundingRect.Y);
            var maxX = line.Words.Max(w => w.BoundingRect.X + w.BoundingRect.Width);
            var maxY = line.Words.Max(w => w.BoundingRect.Y + w.BoundingRect.Height);

            var rect = new PixelRect(
                (int)Math.Floor(minX),
                (int)Math.Floor(minY),
                Math.Max(1, (int)Math.Ceiling(maxX - minX)),
                Math.Max(1, (int)Math.Ceiling(maxY - minY)));

            lines.Add(new Core.Recognition.OcrLine(line.Text, rect, Confidence: 0.9));
        }

        return lines;
    }
}
