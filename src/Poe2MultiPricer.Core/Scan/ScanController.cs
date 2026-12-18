using Poe2MultiPricer.Core.Catalog;
using Poe2MultiPricer.Core.Imaging;
using Poe2MultiPricer.Core.Models;
using Poe2MultiPricer.Core.Pricing;
using Poe2MultiPricer.Core.Recognition;

namespace Poe2MultiPricer.Core.Scan;

/// <summary>
/// Coordinates one single-shot scan:
///   - Prevents overlapping scans.
///   - Never triggers captures on dismiss, auto-hide, scroll, or price refresh.
///   - Keeps screenshot pixels strictly in memory (never writes to disk).
///   - Validates that a supported panel is present before emitting any badges.
/// </summary>
public sealed class ScanController
{
    private readonly RitualRecognizer _ritualRecognizer;
    private readonly ExpeditionRecognizer _expeditionRecognizer;
    private readonly PriceMatcher _priceMatcher;
    private int _isScanning;

    public bool IsScanning => Volatile.Read(ref _isScanning) == 1;

    public ScanController(
        RitualRecognizer ritualRecognizer,
        ExpeditionRecognizer expeditionRecognizer,
        PriceMatcher? priceMatcher = null)
    {
        _ritualRecognizer = ritualRecognizer;
        _expeditionRecognizer = expeditionRecognizer;
        _priceMatcher = priceMatcher ?? new PriceMatcher();
    }

    public async Task<ScanResult?> RunSingleScanAsync(
        RawImage capturedImage,
        LoadedCatalog catalog,
        PriceSnapshot? priceSnapshot,
        AppSettings settings,
        PanelKind forcedPanel = PanelKind.Unknown,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        // Reject overlapping scan activations
        if (Interlocked.CompareExchange(ref _isScanning, 1, 0) != 0)
            return null;

        try
        {
            var now = nowUtc ?? DateTimeOffset.UtcNow;
            var staleAfter = TimeSpan.FromMinutes(Math.Max(1, settings.PriceRefreshMinutes) * 2);
            var isStale = priceSnapshot is null || priceSnapshot.IsStale(staleAfter, now);

            var recognized = new List<RecognizedItem>();
            int skippedAmbiguous = 0;
            PanelKind detectedPanel = PanelKind.Unknown;
            string statusMessage;

            var statusParts = new List<string>();
            if (forcedPanel is PanelKind.Unknown or PanelKind.RitualFavours)
            {
                var ritual = _ritualRecognizer.Recognize(capturedImage, catalog);
                statusParts.Add(ritual.StatusMessage);
                if (ritual.IsValidPanel && ritual.RecognizedItems.Count > 0)
                {
                    detectedPanel = PanelKind.RitualFavours;
                    recognized.AddRange(ritual.RecognizedItems);
                    skippedAmbiguous = ritual.SkippedAmbiguousCount;
                    statusMessage = ritual.StatusMessage;
                }
                else
                {
                    statusMessage = ritual.StatusMessage;
                }
            }
            else
            {
                statusMessage = string.Empty;
            }

            if (detectedPanel == PanelKind.Unknown && (forcedPanel is PanelKind.Unknown or PanelKind.ExpeditionRuneshape))
            {
                var exp = await _expeditionRecognizer.RecognizeAsync(capturedImage, catalog, cancellationToken).ConfigureAwait(false);
                statusParts.Add(exp.StatusMessage);
                if (exp.IsValidPanel)
                {
                    detectedPanel = PanelKind.ExpeditionRuneshape;
                    recognized.AddRange(exp.RecognizedItems);
                    skippedAmbiguous = exp.SkippedAmbiguousCount;
                    statusMessage = exp.StatusMessage;
                }
                else if (string.IsNullOrEmpty(statusMessage))
                {
                    statusMessage = exp.StatusMessage;
                }
            }

            if (detectedPanel == PanelKind.Unknown)
            {
                var detail = statusParts.Count > 0
                    ? string.Join(" | ", statusParts)
                    : "No supported panel recognized.";
                return new ScanResult(
                    DetectedPanel: PanelKind.Unknown,
                    StatusMessage: $"No price badges drawn — {detail}",
                    RecognizedItems: Array.Empty<RecognizedItem>(),
                    Badges: Array.Empty<BadgePlacement>(),
                    SkippedUnpricedCount: 0,
                    SkippedAmbiguousCount: skippedAmbiguous,
                    ScannedAtUtc: now,
                    IsStalePricing: isStale);
            }

            var badges = new List<BadgePlacement>();
            int skippedUnpriced = 0;

            foreach (var item in recognized)
            {
                var multiplyQty = detectedPanel == PanelKind.ExpeditionRuneshape &&
                                  settings.ShowExpeditionRowTotals &&
                                  item.QuantityConfident;

                var quote = _priceMatcher.Match(
                    item: item.Item,
                    snapshot: priceSnapshot,
                    requestedUnit: settings.PriceDisplayUnit,
                    staleAfter: staleAfter,
                    nowUtc: now,
                    explicitIdMappings: settings.ExplicitPriceIdMappings,
                    quantity: item.Quantity,
                    multiplyByQuantity: multiplyQty);

                if (quote is null)
                {
                    skippedUnpriced++;
                    continue;
                }

                badges.Add(new BadgePlacement(
                    Recognized: item,
                    Quote: quote,
                    LocalBounds: item.LocalBounds,
                    DisplayText: quote.FormatBadgeText()));
            }

            if (badges.Count == 0 && recognized.Count > 0)
            {
                statusMessage += " (All matched items are unpriced in the current snapshot.)";
            }
            else if (skippedUnpriced > 0)
            {
                statusMessage += $" ({skippedUnpriced} unpriced skipped)";
            }

            return new ScanResult(
                DetectedPanel: detectedPanel,
                StatusMessage: statusMessage,
                RecognizedItems: recognized,
                Badges: badges,
                SkippedUnpricedCount: skippedUnpriced,
                SkippedAmbiguousCount: skippedAmbiguous,
                ScannedAtUtc: now,
                IsStalePricing: isStale);
        }
        finally
        {
            Interlocked.Exchange(ref _isScanning, 0);
        }
    }
}
