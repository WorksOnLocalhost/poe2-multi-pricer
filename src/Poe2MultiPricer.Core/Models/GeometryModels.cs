using System.Text.Json.Serialization;

namespace Poe2MultiPricer.Core.Models;

public enum PanelKind
{
    Unknown,
    RitualFavours,
    ExpeditionRuneshape
}

public sealed record PixelRect(int X, int Y, int Width, int Height)
{
    [JsonIgnore]
    public int Right => X + Width;

    [JsonIgnore]
    public int Bottom => Y + Height;

    [JsonIgnore]
    public bool IsValid => Width > 0 && Height > 0;
}

public sealed record RecognizedItem(
    PanelKind Panel,
    CatalogItem Item,
    PixelRect LocalBounds,
    double Confidence,
    double MarginOverNextBest,
    int Quantity = 1,
    bool QuantityConfident = false,
    string? Note = null);

public sealed record BadgePlacement(
    RecognizedItem Recognized,
    PriceQuote Quote,
    PixelRect LocalBounds,
    string DisplayText);

public sealed record ScanResult(
    PanelKind DetectedPanel,
    string StatusMessage,
    IReadOnlyList<RecognizedItem> RecognizedItems,
    IReadOnlyList<BadgePlacement> Badges,
    int SkippedUnpricedCount,
    int SkippedAmbiguousCount,
    DateTimeOffset ScannedAtUtc,
    bool IsStalePricing);
