using Poe2MultiPricer.Core.Imaging;
using Poe2MultiPricer.Core.Models;

namespace Poe2MultiPricer.Core.Recognition;

public sealed record OcrLine(string Text, PixelRect Bounds, double Confidence = 1.0);

public interface IOcrEngine
{
    Task<IReadOnlyList<OcrLine>> RecognizeLinesAsync(RawImage image, CancellationToken cancellationToken = default);
}

public sealed class NullOcrEngine : IOcrEngine
{
    public Task<IReadOnlyList<OcrLine>> RecognizeLinesAsync(RawImage image, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<OcrLine>>(Array.Empty<OcrLine>());
}
