using System.Text.RegularExpressions;
using Poe2MultiPricer.Core.Catalog;
using Poe2MultiPricer.Core.Imaging;
using Poe2MultiPricer.Core.Models;

namespace Poe2MultiPricer.Core.Recognition;

public sealed record ExpeditionRecognitionResult(
    bool IsValidPanel,
    string StatusMessage,
    IReadOnlyList<RecognizedItem> RecognizedItems,
    int SkippedClippedCount,
    int SkippedAmbiguousCount);

/// <summary>
/// Recognizes visible Expedition Runeshape Combinations reward rows using local OCR.
/// - Conservative normalization and exact normalized catalog name match (no fuzzy guessing).
/// - Skips rows clipped at the top or bottom edges of the calibrated region.
/// - Anchors each badge to the exact visible row bounding box.
/// - Extracts optional quantity ONLY when cleanly formatted (e.g., "3x Divine Orb" or "Divine Orb x3").
/// </summary>
public sealed partial class ExpeditionRecognizer
{
    private readonly IOcrEngine _ocrEngine;
    private readonly int _clipEdgeMarginPx;

    public ExpeditionRecognizer(IOcrEngine ocrEngine, int clipEdgeMarginPx = 1)
    {
        _ocrEngine = ocrEngine;
        _clipEdgeMarginPx = clipEdgeMarginPx;
    }

    public async Task<ExpeditionRecognitionResult> RecognizeAsync(
        RawImage region,
        LoadedCatalog catalog,
        CancellationToken cancellationToken = default)
    {
        if (region.Width < 60 || region.Height < 30)
            return new ExpeditionRecognitionResult(false, "Capture region too small for Expedition Runeshape panel.", Array.Empty<RecognizedItem>(), 0, 0);

        var lines = await _ocrEngine.RecognizeLinesAsync(region, cancellationToken).ConfigureAwait(false);
        if (lines.Count == 0)
            return new ExpeditionRecognitionResult(false, "No readable reward text detected in region.", Array.Empty<RecognizedItem>(), 0, 0);

        var recognized = new List<RecognizedItem>();
        int skippedClipped = 0;
        int skippedAmbiguous = 0;
        var unmatchedSamples = new List<string>();

        // Lazy exact lookup ignoring only apostrophes (handles OCR dropping "'" in "Jeweller's Orb")
        var byNoApostrophe = catalog.Catalog.Items
            .GroupBy(i => CatalogLoader.StripApostrophes(i.NormalizedName), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        foreach (var line in lines.OrderBy(l => l.Bounds.Y))
        {
            if (string.IsNullOrWhiteSpace(line.Text))
                continue;

            // Skip rows clipped by top/bottom edges of the capture viewport
            if (line.Bounds.Y <= _clipEdgeMarginPx || line.Bounds.Bottom >= region.Height - _clipEdgeMarginPx)
            {
                skippedClipped++;
                continue;
            }

            var (cleanName, qty, qtyConfident) = ParseRewardText(line.Text);
            var norm = CatalogLoader.NormalizeName(cleanName);
            if (norm.Length < 3)
                continue;

            if ((!catalog.ItemsByNormalizedName.TryGetValue(norm, out var matches) || matches.Count == 0) &&
                (!byNoApostrophe.TryGetValue(CatalogLoader.StripApostrophes(norm), out matches) || matches.Count == 0))
            {
                if (unmatchedSamples.Count < 3)
                    unmatchedSamples.Add(line.Text.Trim());
                continue;
            }

            CatalogItem item;
            if (matches.Count == 1)
            {
                item = matches[0];
            }
            else
            {
                // If all matching entries are the same unique (e.g. standard base vs Runemastered/Runeforged
                // league variant), prefer the standard base entry instead of dropping it as ambiguous.
                var allUniques = matches.All(m => m.IsUnique);
                var standardBase = allUniques
                    ? matches.FirstOrDefault(m =>
                        !(m.BaseType?.StartsWith("Runemastered ", StringComparison.OrdinalIgnoreCase) ?? false) &&
                        !(m.BaseType?.StartsWith("Runeforged ", StringComparison.OrdinalIgnoreCase) ?? false))
                    : null;

                if (standardBase is not null)
                {
                    item = standardBase;
                }
                else
                {
                    skippedAmbiguous++;
                    continue;
                }
            }

            recognized.Add(new RecognizedItem(
                Panel: PanelKind.ExpeditionRuneshape,
                Item: item,
                LocalBounds: line.Bounds,
                Confidence: line.Confidence,
                MarginOverNextBest: 1.0,
                Quantity: qty,
                QuantityConfident: qtyConfident));
        }

        var isValid = recognized.Count > 0 || skippedClipped > 0;
        var unmatchedNote = unmatchedSamples.Count > 0
            ? $" | unmatched: {string.Join("; ", unmatchedSamples.Select(s => $"\"{s}\""))}"
            : string.Empty;
        var status = isValid
            ? $"Expedition Runeshape: matched {recognized.Count}/{lines.Count} OCR row(s) (skipped {skippedClipped} clipped, {skippedAmbiguous} ambiguous){unmatchedNote}."
            : $"Expedition Runeshape: OCR read {lines.Count} row(s), 0 matched catalog{unmatchedNote}.";

        return new ExpeditionRecognitionResult(isValid, status, recognized, skippedClipped, skippedAmbiguous);
    }

    public static (string ItemName, int Quantity, bool QuantityConfident) ParseRewardText(string rawText)
    {
        var trimmed = rawText.Trim();

        // Clean numeric leading quantity: e.g. "3x Divine Orb" or "3 × Divine Orb"
        var leadMatch = LeadingQtyRegex().Match(trimmed);
        if (leadMatch.Success && int.TryParse(leadMatch.Groups[1].Value, out var leadQty) && leadQty > 0 && leadQty <= 999)
        {
            return (leadMatch.Groups[2].Value.Trim(), leadQty, true);
        }

        // OCR-confused leading quantity: Windows.Media.Ocr frequently reads "1x" as "IX", "Ix", "lx", or "|x"
        // on PoE 2's Runeshape parchment font. Strip the prefix so the item name matches exactly,
        // while marking QuantityConfident=false so row totals never multiply an uncertain OCR digit.
        var ocrLeadMatch = OcrConfusedLeadingQtyRegex().Match(trimmed);
        if (ocrLeadMatch.Success)
        {
            var rawQtyToken = ocrLeadMatch.Groups[1].Value
                .Replace('I', '1')
                .Replace('i', '1')
                .Replace('l', '1')
                .Replace('L', '1')
                .Replace('t', '1')
                .Replace('|', '1')
                .Replace('!', '1')
                .Replace('O', '0')
                .Replace('S', '5');
            if (int.TryParse(rawQtyToken, out var fixedQty) && fixedQty > 0 && fixedQty <= 999)
            {
                return (ocrLeadMatch.Groups[2].Value.Trim(), fixedQty, false);
            }
        }

        // e.g. "Divine Orb x3" or "Divine Orb ×3"
        var trailMatch = TrailingQtyRegex().Match(trimmed);
        if (trailMatch.Success && int.TryParse(trailMatch.Groups[2].Value, out var trailQty) && trailQty > 0 && trailQty <= 999)
        {
            return (trailMatch.Groups[1].Value.Trim(), trailQty, true);
        }

        // Strip common trailing punctuation from OCR
        var cleaned = trimmed.Trim(' ', '.', ',', ':', ';', '|');
        return (cleaned, 1, false);
    }

    [GeneratedRegex(@"^(\d{1,3})\s*[xX×]\s+(.+)$")]
    private static partial Regex LeadingQtyRegex();

    [GeneratedRegex(@"^[•\-\]\|\s]*([0-9IilLt|!OS]{1,3})\s*[xX×]\s+(.+)$")]
    private static partial Regex OcrConfusedLeadingQtyRegex();

    [GeneratedRegex(@"^(.+?)\s+[xX×]\s*(\d{1,3})$")]
    private static partial Regex TrailingQtyRegex();
}
