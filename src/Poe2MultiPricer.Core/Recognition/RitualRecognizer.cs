using Poe2MultiPricer.Core.Catalog;
using Poe2MultiPricer.Core.Imaging;
using Poe2MultiPricer.Core.Models;

namespace Poe2MultiPricer.Core.Recognition;

public sealed class RitualRecognizerOptions
{
    public double MinMatchScore { get; set; } = 0.72;
    public double MinMarginOverNextBest { get; set; } = 0.08;
    public int TemplateSize { get; set; } = 32;
    public int MinOccupiedCellsToValidate { get; set; } = 1;
    public double OccupancyLumaThreshold { get; set; } = 26.0;
    public double OccupancyStdDevThreshold { get; set; } = 11.0;
    public bool MaskStackCountCorner { get; set; } = true;
    public bool MaskRitualEmblemCorner { get; set; } = true;
}

public sealed record RitualRecognitionResult(
    bool IsValidPanel,
    string StatusMessage,
    IReadOnlyList<RecognizedItem> RecognizedItems,
    int SkippedAmbiguousCount,
    IReadOnlyList<PixelRect> DetectedItemBounds);

/// <summary>
/// Recognizes supported Ritual Favours items using local template matching.
///
/// Two-mode detection:
///   1) Regular grid mode (real PoE 2 Ritual Favours panel): detects the periodic dark-grid
///      lines to recover exact cell rectangles independent of stack counts, gold borders,
///      cursors, or side decorations, then scores black-composited Spatial RGB NCC with
///      top-left stack-count and bottom-right Ritual emblem masking.
///   2) Connected-component fallback (grid-less scenes / synthetic fixtures): isolates
///      foreground blobs with thin gold-border separation and matches raw + trimmed templates.
///
/// Enforces BOTH a minimum match score AND a margin over the next-best candidate.
/// Identical or near-identical icons (e.g., Chaos / Greater Chaos / Perfect Chaos, or
/// Omen of Resurgence / Sinistral Erasure) are intentionally left unpriced.
/// </summary>
public sealed class RitualRecognizer
{
    private readonly RitualRecognizerOptions _options;

    public RitualRecognizer(RitualRecognizerOptions? options = null)
    {
        _options = options ?? new RitualRecognizerOptions();
    }

    public RitualRecognitionResult Recognize(RawImage region, LoadedCatalog catalog)
    {
        if (region.Width < 40 || region.Height < 40)
            return new RitualRecognitionResult(false, "Capture region too small for Ritual Favours grid.", Array.Empty<RecognizedItem>(), 0, Array.Empty<PixelRect>());

        var (meanLuma, stdLuma) = ComputeImageStats(region);
        if (meanLuma > 135 || stdLuma < 8)
            return new RitualRecognitionResult(false, "Region does not appear to be a Ritual Favours panel.", Array.Empty<RecognizedItem>(), 0, Array.Empty<PixelRect>());

        if (TryDetectRegularGrid(region, out var gridCols, out var gridRows))
        {
            return RecognizeOnRegularGrid(region, catalog, gridCols, gridRows);
        }

        return RecognizeOnConnectedComponents(region, catalog);
    }

    private RitualRecognitionResult RecognizeOnRegularGrid(
        RawImage region,
        LoadedCatalog catalog,
        List<(int Start, int Size)> colSpans,
        List<(int Start, int Size)> rowSpans)
    {
        var bgLuma = EstimateBackgroundLuma(region);
        var matchSize = _options.TemplateSize;

        // Pre-prepare square (1x1) and multi-cell templates composited against dark background.
        // Deduplicate Runemastered/Runeforged unique entries that share the EXACT same name and
        // icon SHA-256 as their standard base unique so a unique never ties with itself (margin = 0).
        var dedupedItems = DeduplicateUniqueVariantTemplates(catalog.TemplateItems);
        var squareTemplates = new List<(CatalogItem Item, RawImage Resized)>();
        var multiTemplates = new List<(CatalogItem Item, int SpanW, int SpanH, RawImage Resized)>();

        foreach (var item in dedupedItems)
        {
            if (!catalog.TemplatesByItemId.TryGetValue(item.Id, out var raw))
                continue;

            var spanW = item.GridWidth is > 0 ? item.GridWidth.Value : Math.Max(1, (int)Math.Round(raw.Width / 64.0));
            var spanH = item.GridHeight is > 0 ? item.GridHeight.Value : Math.Max(1, (int)Math.Round(raw.Height / 64.0));
            var aspect = (double)raw.Width / Math.Max(1, raw.Height);

            if (spanW == 1 && spanH == 1 && aspect >= 0.85 && aspect <= 1.18)
            {
                squareTemplates.Add((item, raw.Resize(matchSize, matchSize)));
            }
            else
            {
                var canonicalAspect = (double)spanW / Math.Max(1, spanH);
                var mh = Math.Clamp((int)Math.Round(matchSize / Math.Max(0.25, canonicalAspect)), 16, matchSize * 4);
                multiTemplates.Add((item, spanW, spanH, raw.Resize(matchSize, mh)));
            }
        }

        var recognized = new List<RecognizedItem>();
        var occupiedBoxes = new List<PixelRect>();
        var claimedCells = new bool[colSpans.Count, rowSpans.Count];
        int ambiguousCount = 0;
        double highestObservedScore = double.NegativeInfinity;

        // Evaluate occupied cells
        for (var r = 0; r < rowSpans.Count; r++)
        {
            for (var c = 0; c < colSpans.Count; c++)
            {
                var cell = new PixelRect(colSpans[c].Start, rowSpans[r].Start, colSpans[c].Size, rowSpans[r].Size);
                if (!IsCellOccupied(region, cell, bgLuma))
                    continue;

                occupiedBoxes.Add(cell);

                // Pre-compute the 9 gently shifted resized crops ONCE per cell (~12x speedup)
                var shiftedCrops = BuildShiftedCrops(region, cell, matchSize, matchSize);
                var centerCrop = shiftedCrops.Count >= 5 ? shiftedCrops[4] : shiftedCrops[0];

                // First evaluate 1x1 square templates with gentle ±2px alignment
                double bestScore = double.NegativeInfinity;
                double secondScore = double.NegativeInfinity;
                CatalogItem? bestItem = null;
                CatalogItem? secondItem = null;

                foreach (var (item, tmpl) in squareTemplates)
                {
                    var centerSc = ComputeSpatialRgbNcc(centerCrop, tmpl, _options.MaskStackCountCorner, _options.MaskRitualEmblemCorner);
                    var score = centerSc >= 0.45
                        ? ScoreSpatialRgbPrecomputed(shiftedCrops, tmpl, _options.MaskStackCountCorner, _options.MaskRitualEmblemCorner)
                        : centerSc;
                    if (score > highestObservedScore)
                        highestObservedScore = score;

                    if (score > bestScore)
                    {
                        secondScore = bestScore;
                        secondItem = bestItem;
                        bestScore = score;
                        bestItem = item;
                    }
                    else if (score > secondScore)
                    {
                        secondScore = score;
                        secondItem = item;
                    }
                }

                // Only accept if not already claimed by a multi-cell match
                if (!claimedCells[c, r] && bestItem is not null && bestScore >= _options.MinMatchScore)
                {
                    var margin = double.IsNegativeInfinity(secondScore) ? 1.0 : bestScore - secondScore;
                    var sameGroup =
                        !string.IsNullOrWhiteSpace(bestItem.Recognition?.AmbiguousGroup) &&
                        secondItem is not null &&
                        string.Equals(bestItem.Recognition.AmbiguousGroup, secondItem.Recognition?.AmbiguousGroup, StringComparison.OrdinalIgnoreCase);

                    if (sameGroup || margin < _options.MinMarginOverNextBest)
                    {
                        ambiguousCount++;
                    }
                    else
                    {
                        claimedCells[c, r] = true;
                        recognized.Add(new RecognizedItem(
                            Panel: PanelKind.RitualFavours,
                            Item: bestItem,
                            LocalBounds: cell,
                            Confidence: bestScore,
                            MarginOverNextBest: margin,
                            Quantity: 1,
                            QuantityConfident: false));
                    }
                }
            }
        }

        // Evaluate multi-cell items (e.g., 1x3 weapons, 2x3 body armours/shields, 2x1 belts,
        // 2x2 helmets/gloves/boots, 3x2 Head of the King) grouped by footprint so shifted crops
        // are built once per candidate box and margin over the runner-up is enforced.
        var multiGroups = multiTemplates
            .GroupBy(t => (t.SpanW, t.SpanH))
            .OrderByDescending(g => g.Key.SpanW * g.Key.SpanH);

        var multiProposals = new List<(RecognizedItem Item, int Col, int Row, int SpanW, int SpanH)>();
        var occupiedGrid = new bool[colSpans.Count, rowSpans.Count];
        foreach (var cellRect in occupiedBoxes)
        {
            var ci = colSpans.FindIndex(cs => cs.Start == cellRect.X && cs.Size == cellRect.Width);
            var ri = rowSpans.FindIndex(rs => rs.Start == cellRect.Y && rs.Size == cellRect.Height);
            if (ci >= 0 && ri >= 0) occupiedGrid[ci, ri] = true;
        }

        foreach (var group in multiGroups)
        {
            var (spanW, spanH) = group.Key;
            var groupTemplates = group.ToList();
            if (spanW > colSpans.Count || spanH > rowSpans.Count) continue;

            for (var r = 0; r <= rowSpans.Count - spanH; r++)
            {
                for (var c = 0; c <= colSpans.Count - spanW; c++)
                {
                    var anyClaimed = false;
                    var occupiedCells = 0;
                    for (var dr = 0; dr < spanH; dr++)
                    {
                        for (var dc = 0; dc < spanW; dc++)
                        {
                            if (claimedCells[c + dc, r + dr]) anyClaimed = true;
                            if (occupiedGrid[c + dc, r + dr]) occupiedCells++;
                        }
                    }
                    // Diagonal weapons/shields (e.g. a 2x3 mace) can leave 1-2 corner cells mostly dark background.
                    // Require at least half the cells to be occupied (and >= 2 cells for multi-cell footprints).
                    var minOcc = Math.Max(2, (spanW * spanH + 1) / 2);
                    if (anyClaimed || occupiedCells < minOcc) continue;

                    var x0 = colSpans[c].Start;
                    var y0 = rowSpans[r].Start;
                    var x1 = colSpans[c + spanW - 1].Start + colSpans[c + spanW - 1].Size;
                    var y1 = rowSpans[r + spanH - 1].Start + rowSpans[r + spanH - 1].Size;
                    var multiBox = new PixelRect(x0, y0, x1 - x0, y1 - y0);

                    var firstTmpl = groupTemplates[0].Resized;
                    var shiftedCrops = BuildShiftedCrops(region, multiBox, firstTmpl.Width, firstTmpl.Height);
                    var centerCrop = shiftedCrops.Count >= 5 ? shiftedCrops[4] : shiftedCrops[0];

                    double bestScore = double.NegativeInfinity;
                    double secondScore = double.NegativeInfinity;
                    CatalogItem? bestItem = null;
                    // For multi-cell uniques: no stack count corner, and the Ritual emblem only sits
                    // in the bottom-right corner of the single bottom-right cell.
                    var embStartX = 1.0 - (0.44 / spanW);
                    var embStartY = 1.0 - (0.44 / spanH);

                    foreach (var (item, _, _, tmpl) in groupTemplates)
                    {
                        // Fast reject non-matching multi-cell templates on the center crop before running 9 shifts
                        var centerSc = ComputeSpatialRgbNcc(centerCrop, tmpl, maskStackCountCorner: false, maskRitualEmblemCorner: _options.MaskRitualEmblemCorner, emblemStartX: embStartX, emblemStartY: embStartY);
                        var sc = centerSc >= 0.45
                            ? ScoreSpatialRgbPrecomputed(shiftedCrops, tmpl, maskStackCount: false, maskRitualEmblem: _options.MaskRitualEmblemCorner, emblemStartX: embStartX, emblemStartY: embStartY)
                            : centerSc;
                        if (sc > highestObservedScore) highestObservedScore = sc;
                        if (sc > bestScore)
                        {
                            secondScore = bestScore;
                            bestScore = sc;
                            bestItem = item;
                        }
                        else if (sc > secondScore)
                        {
                            secondScore = sc;
                        }
                    }

                    if (bestItem is null || bestScore < Math.Max(_options.MinMatchScore, 0.78))
                        continue;

                    var margin = double.IsNegativeInfinity(secondScore) ? 1.0 : bestScore - secondScore;
                    if (margin < _options.MinMarginOverNextBest)
                    {
                        ambiguousCount++;
                        continue;
                    }

                    multiProposals.Add((
                        new RecognizedItem(
                            Panel: PanelKind.RitualFavours,
                            Item: bestItem,
                            LocalBounds: multiBox,
                            Confidence: bestScore,
                            MarginOverNextBest: margin,
                            Quantity: 1,
                            QuantityConfident: false),
                        c, r, spanW, spanH));
                }
            }
        }

        // Accept highest-scoring non-overlapping multi-cell proposals greedily
        foreach (var prop in multiProposals.OrderByDescending(p => p.Item.Confidence))
        {
            var overlap = false;
            for (var dr = 0; dr < prop.SpanH && !overlap; dr++)
                for (var dc = 0; dc < prop.SpanW; dc++)
                    if (claimedCells[prop.Col + dc, prop.Row + dr]) { overlap = true; break; }
            if (overlap) continue;

            for (var dr = 0; dr < prop.SpanH; dr++)
                for (var dc = 0; dc < prop.SpanW; dc++)
                    claimedCells[prop.Col + dc, prop.Row + dr] = true;

            recognized.Add(prop.Item);
        }

        if (occupiedBoxes.Count < _options.MinOccupiedCellsToValidate)
            return new RitualRecognitionResult(false, "No occupied Ritual Favours cells detected in grid.", Array.Empty<RecognizedItem>(), 0, Array.Empty<PixelRect>());

        var bestStr = double.IsNegativeInfinity(highestObservedScore) ? "n/a" : highestObservedScore.ToString("0.00");
        var status = recognized.Count > 0
            ? $"Ritual Favours: recognized {recognized.Count} item(s) across {occupiedBoxes.Count} cell(s) (grid {colSpans.Count}x{rowSpans.Count}, best={bestStr}, ambig={ambiguousCount})."
            : $"Ritual Favours: 0 confident matches in {occupiedBoxes.Count} cell(s) (grid {colSpans.Count}x{rowSpans.Count}, best={bestStr}, threshold={_options.MinMatchScore:0.00}, ambig={ambiguousCount}).";

        return new RitualRecognitionResult(true, status, recognized, ambiguousCount, occupiedBoxes);
    }

    private RitualRecognitionResult RecognizeOnConnectedComponents(RawImage region, LoadedCatalog catalog)
    {
        var cellBoxes = DetectOccupiedComponentBounds(region);
        if (cellBoxes.Count < _options.MinOccupiedCellsToValidate)
            return new RitualRecognitionResult(false, "No Ritual Favours item slots detected in region.", Array.Empty<RecognizedItem>(), 0, Array.Empty<PixelRect>());

        var recognized = new List<RecognizedItem>();
        var ambiguousCount = 0;
        double highestObservedScore = double.NegativeInfinity;

        var scaledTemplates = new List<(CatalogItem Item, RawImage Raw, RawImage Trimmed)>(catalog.TemplateItems.Count);
        foreach (var item in DeduplicateUniqueVariantTemplates(catalog.TemplateItems))
        {
            if (catalog.TemplatesByItemId.TryGetValue(item.Id, out var tmpl))
            {
                scaledTemplates.Add((item, tmpl, TrimTransparentBorder(tmpl)));
            }
        }

        foreach (var box in cellBoxes)
        {
            var crop = region.Crop(box);
            var boxAspect = (double)box.Width / Math.Max(1, box.Height);

            double bestScore = double.NegativeInfinity;
            double secondScore = double.NegativeInfinity;
            CatalogItem? bestItem = null;
            CatalogItem? secondItem = null;

            foreach (var (item, rawTmpl, trimmedTmpl) in scaledTemplates)
            {
                var rawScore = ScoreTemplateMaskedNcc(crop, boxAspect, rawTmpl);
                var trimScore = !ReferenceEquals(trimmedTmpl, rawTmpl)
                    ? ScoreTemplateMaskedNcc(crop, boxAspect, trimmedTmpl)
                    : double.NegativeInfinity;

                var score = Math.Max(rawScore, trimScore);
                if (double.IsNegativeInfinity(score))
                    continue;

                if (score > highestObservedScore)
                    highestObservedScore = score;

                if (score > bestScore)
                {
                    secondScore = bestScore;
                    secondItem = bestItem;
                    bestScore = score;
                    bestItem = item;
                }
                else if (score > secondScore)
                {
                    secondScore = score;
                    secondItem = item;
                }
            }

            if (bestItem is null || bestScore < _options.MinMatchScore)
                continue;

            var margin = double.IsNegativeInfinity(secondScore) ? 1.0 : bestScore - secondScore;
            var sameGroup =
                !string.IsNullOrWhiteSpace(bestItem.Recognition?.AmbiguousGroup) &&
                secondItem is not null &&
                string.Equals(bestItem.Recognition.AmbiguousGroup, secondItem.Recognition?.AmbiguousGroup, StringComparison.OrdinalIgnoreCase);

            if (sameGroup || margin < _options.MinMarginOverNextBest)
            {
                ambiguousCount++;
                continue;
            }

            recognized.Add(new RecognizedItem(
                Panel: PanelKind.RitualFavours,
                Item: bestItem,
                LocalBounds: box,
                Confidence: bestScore,
                MarginOverNextBest: margin,
                Quantity: 1,
                QuantityConfident: false));
        }

        var bestStr = double.IsNegativeInfinity(highestObservedScore) ? "n/a" : highestObservedScore.ToString("0.00");
        var status = recognized.Count > 0
            ? $"Ritual Favours: recognized {recognized.Count} item(s) across {cellBoxes.Count} slot group(s) (best={bestStr}, ambig={ambiguousCount})."
            : $"Ritual Favours: 0 confident matches in {cellBoxes.Count} slot group(s) (best={bestStr}, threshold={_options.MinMatchScore:0.00}, ambig={ambiguousCount}).";

        return new RitualRecognitionResult(true, status, recognized, ambiguousCount, cellBoxes);
    }

    /// <summary>
    /// Detects the periodic thin gray/brown grid lines of PoE 2's Ritual Favours panel
    /// using thin-ridge projection + spacing consensus. Immune to occupied items, cursors,
    /// top status banners, and decorative side borders/candles.
    /// </summary>
    public static bool TryDetectRegularGrid(
        RawImage region,
        out List<(int Start, int Size)> colSpans,
        out List<(int Start, int Size)> rowSpans)
    {
        colSpans = new List<(int, int)>();
        rowSpans = new List<(int, int)>();

        if (region.Width < 180 || region.Height < 180)
            return false;

        var rowScore = new double[region.Height];
        var colScore = new double[region.Width];

        // Thin-ridge score: a real grid line is slightly brighter (luma 12..85) than
        // both adjacent dark cell interiors 2px away.
        for (var y = 2; y < region.Height - 2; y++)
        {
            int hits = 0;
            for (var x = 4; x < region.Width - 4; x += 2)
            {
                var l = PixelLuma(region, x, y);
                if (l < 11 || l > 95) continue;
                var up = PixelLuma(region, x, y - 2);
                var dn = PixelLuma(region, x, y + 2);
                if (l > up + 4 && l > dn + 4 && up < 40 && dn < 40)
                    hits++;
            }
            rowScore[y] = hits / Math.Max(1.0, (region.Width - 8) / 2.0);
        }

        for (var x = 2; x < region.Width - 2; x++)
        {
            int hits = 0;
            for (var y = 4; y < region.Height - 4; y += 2)
            {
                var l = PixelLuma(region, x, y);
                if (l < 11 || l > 95) continue;
                var lf = PixelLuma(region, x - 2, y);
                var rt = PixelLuma(region, x + 2, y);
                if (l > lf + 4 && l > rt + 4 && lf < 40 && rt < 40)
                    hits++;
            }
            colScore[x] = hits / Math.Max(1.0, (region.Height - 8) / 2.0);
        }

        var rowPeaks = FindRidgePeaks(rowScore, minScore: 0.18, minDist: 28);
        var colPeaks = FindRidgePeaks(colScore, minScore: 0.18, minDist: 28);

        if (!TryFitPeriodicLines(rowPeaks, region.Height, out var rowLines, pos => IsDarkGridStrip(region, isRow: true, pos)) ||
            !TryFitPeriodicLines(colPeaks, region.Width, out var colLines, pos => IsDarkGridStrip(region, isRow: false, pos)))
        {
            return false;
        }

        if (rowLines.Count < 4 || colLines.Count < 4)
            return false;

        var pitchY = (rowLines[^1] - rowLines[0]) / Math.Max(1.0, rowLines.Count - 1);
        var pitchX = (colLines[^1] - colLines[0]) / Math.Max(1.0, colLines.Count - 1);
        var ratio = pitchX / Math.Max(1.0, pitchY);
        if (ratio < 0.82 || ratio > 1.18)
            return false;

        for (var i = 0; i < colLines.Count - 1; i++)
        {
            var x0 = (int)Math.Round(colLines[i]);
            var x1 = (int)Math.Round(colLines[i + 1]);
            if (x1 - x0 >= 24 && x0 >= 0 && x1 <= region.Width)
                colSpans.Add((x0, x1 - x0));
        }

        for (var i = 0; i < rowLines.Count - 1; i++)
        {
            var y0 = (int)Math.Round(rowLines[i]);
            var y1 = (int)Math.Round(rowLines[i + 1]);
            if (y1 - y0 >= 24 && y0 >= 0 && y1 <= region.Height)
                rowSpans.Add((y0, y1 - y0));
        }

        return colSpans.Count >= 3 && rowSpans.Count >= 3;
    }

    private static List<int> FindRidgePeaks(double[] scores, double minScore, int minDist)
    {
        var candidates = new List<(int Pos, double Score)>();
        for (var i = 1; i < scores.Length - 1; i++)
        {
            if (scores[i] >= minScore && scores[i] >= scores[i - 1] && scores[i] >= scores[i + 1])
                candidates.Add((i, scores[i]));
        }

        var selected = new List<int>();
        foreach (var c in candidates.OrderByDescending(c => c.Score))
        {
            if (selected.All(p => Math.Abs(p - c.Pos) >= minDist))
                selected.Add(c.Pos);
        }
        selected.Sort();
        return selected;
    }

    private static bool TryFitPeriodicLines(List<int> peaks, int maxExtent, out List<double> fittedLines, Func<int, bool> isDarkInteriorStrip)
    {
        fittedLines = new List<double>();
        if (peaks.Count < 4) return false;

        var diffs = new List<int>();
        for (var i = 0; i < peaks.Count - 1; i++)
        {
            var d = peaks[i + 1] - peaks[i];
            if (d >= 28 && d <= 160)
                diffs.Add(d);
        }
        if (diffs.Count < 2) return false;
        diffs.Sort();
        double approxPitch = diffs[diffs.Count / 2];

        // Find consensus (origin, pitch) across peak pairs that match approxPitch
        int bestInliers = 0;
        double bestOrigin = peaks[0];
        double bestPitch = approxPitch;

        for (var i = 0; i < peaks.Count; i++)
        {
            for (var j = i + 1; j < peaks.Count; j++)
            {
                var span = peaks[j] - peaks[i];
                var steps = (int)Math.Round(span / approxPitch);
                if (steps < 1 || steps > 20) continue;
                var candidatePitch = (double)span / steps;
                if (Math.Abs(candidatePitch - approxPitch) > approxPitch * 0.12) continue;

                var inliers = 0;
                for (var k = 0; k < peaks.Count; k++)
                {
                    var rem = (peaks[k] - peaks[i]) / candidatePitch;
                    var dist = Math.Abs(rem - Math.Round(rem)) * candidatePitch;
                    if (dist <= 3.0) inliers++;
                }

                if (inliers > bestInliers)
                {
                    bestInliers = inliers;
                    bestOrigin = peaks[i];
                    bestPitch = candidatePitch;
                }
            }
        }

        if (bestInliers < 4) return false;

        // Refine origin & pitch with least-squares over inlier peaks
        var xs = new List<double>();
        var ys = new List<double>();
        foreach (var p in peaks)
        {
            var idx = Math.Round((p - bestOrigin) / bestPitch);
            if (Math.Abs((p - bestOrigin) - idx * bestPitch) <= 3.5)
            {
                xs.Add(idx);
                ys.Add(p);
            }
        }
        if (xs.Count < 4) return false;

        var meanX = xs.Average();
        var meanY = ys.Average();
        double sxx = 0, sxy = 0;
        for (var i = 0; i < xs.Count; i++)
        {
            sxx += (xs[i] - meanX) * (xs[i] - meanX);
            sxy += (xs[i] - meanX) * (ys[i] - meanY);
        }
        if (sxx < 1e-6) return false;

        var refinedPitch = sxy / sxx;
        var refinedOrigin = meanY - refinedPitch * meanX;

        // Walk strictly over the observed inlier grid range; extend by 1 cell when the
        // adjacent strip's interior is mostly dark grid background (keeps occupied outer col 0
        // even if its outer border is obscured, while rejecting Tribute banners/candles).
        var minIdx = (int)Math.Floor(xs.Min());
        var maxIdx = (int)Math.Ceiling(xs.Max());
        var prevStart = (int)Math.Round(refinedOrigin + (minIdx - 1) * refinedPitch);
        var prevCenter = (int)Math.Round(refinedOrigin + (minIdx - 0.5) * refinedPitch);
        if (prevStart >= -2 && prevCenter >= 0 && prevCenter < maxExtent && isDarkInteriorStrip(prevCenter))
            minIdx--;
        var nextEnd = (int)Math.Round(refinedOrigin + (maxIdx + 1) * refinedPitch);
        var nextCenter = (int)Math.Round(refinedOrigin + (maxIdx + 0.5) * refinedPitch);
        if (nextEnd <= maxExtent + 2 && nextCenter >= 0 && nextCenter < maxExtent && isDarkInteriorStrip(nextCenter))
            maxIdx++;

        for (var idx = minIdx; idx <= maxIdx; idx++)
        {
            var pos = refinedOrigin + idx * refinedPitch;
            if (pos >= -2 && pos <= maxExtent + 2)
                fittedLines.Add(Math.Clamp(pos, 0, maxExtent));
        }

        return fittedLines.Count >= 4;
    }

    private static bool IsDarkGridStrip(RawImage region, bool isRow, int center)
    {
        int dark = 0, total = 0;
        if (isRow)
        {
            if ((uint)center >= (uint)region.Height) return false;
            for (var x = region.Width / 4; x < region.Width - 4; x += 4)
            {
                if (PixelLuma(region, x, center) < 22) dark++;
                total++;
            }
        }
        else
        {
            if ((uint)center >= (uint)region.Width) return false;
            for (var y = region.Height / 4; y < region.Height - 4; y += 4)
            {
                if (PixelLuma(region, center, y) < 22) dark++;
                total++;
            }
        }
        return total > 0 && dark * 10 >= total * 3;
    }

    public static List<CatalogItem> DeduplicateUniqueVariantTemplates(IReadOnlyList<CatalogItem> items)
    {
        var result = new List<CatalogItem>(items.Count);
        var uniqueByNameSha = new Dictionary<string, List<CatalogItem>>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            if (item.IsUnique && !string.IsNullOrWhiteSpace(item.ImageSha256))
            {
                var key = $"{CatalogLoader.NormalizeName(item.Name)}|{item.ImageSha256}";
                if (!uniqueByNameSha.TryGetValue(key, out var list))
                {
                    list = new List<CatalogItem>();
                    uniqueByNameSha[key] = list;
                }
                list.Add(item);
            }
            else
            {
                result.Add(item);
            }
        }

        foreach (var group in uniqueByNameSha.Values)
        {
            if (group.Count == 1)
            {
                result.Add(group[0]);
                continue;
            }
            // Prefer the standard base type over Runemastered/Runeforged league variants that share the exact same icon.
            var standard = group.FirstOrDefault(i =>
                !(i.BaseType?.StartsWith("Runemastered ", StringComparison.OrdinalIgnoreCase) ?? false) &&
                !(i.BaseType?.StartsWith("Runeforged ", StringComparison.OrdinalIgnoreCase) ?? false));
            result.Add(standard ?? group[0]);
        }

        return result;
    }

    private static bool IsCellOccupied(RawImage region, PixelRect cell, double bgLuma)
    {
        var padX = Math.Max(3, cell.Width / 8);
        var padY = Math.Max(3, cell.Height / 8);
        var x0 = Math.Clamp(cell.X + padX, 0, region.Width - 1);
        var y0 = Math.Clamp(cell.Y + padY, 0, region.Height - 1);
        var x1 = Math.Clamp(cell.Right - padX, x0 + 1, region.Width);
        var y1 = Math.Clamp(cell.Bottom - padY, y0 + 1, region.Height);

        double sum = 0, sumSq = 0;
        int count = 0;
        for (var y = y0; y < y1; y += 2)
        {
            for (var x = x0; x < x1; x += 2)
            {
                var l = PixelLuma(region, x, y);
                sum += l;
                sumSq += l * l;
                count++;
            }
        }
        if (count == 0) return false;
        var mean = sum / count;
        var std = Math.Sqrt(Math.Max(0, sumSq / count - mean * mean));
        return mean > bgLuma + 10.0 || std > 10.5;
    }

    private static List<RawImage> BuildShiftedCrops(RawImage region, PixelRect cell, int targetW, int targetH)
    {
        var list = new List<RawImage>(9);
        ReadOnlySpan<int> offsets = stackalloc int[] { -2, 0, 2 };
        foreach (var dy in offsets)
        {
            foreach (var dx in offsets)
            {
                var x = Math.Clamp(cell.X + dx, 0, Math.Max(0, region.Width - cell.Width));
                var y = Math.Clamp(cell.Y + dy, 0, Math.Max(0, region.Height - cell.Height));
                var w = Math.Min(cell.Width, region.Width - x);
                var h = Math.Min(cell.Height, region.Height - y);
                if (w < 16 || h < 16) continue;
                list.Add(region.Crop(new PixelRect(x, y, w, h)).Resize(targetW, targetH));
            }
        }
        return list;
    }

    private static double ScoreSpatialRgbPrecomputed(
        List<RawImage> shiftedCrops,
        RawImage resizedTemplate,
        bool maskStackCount,
        bool maskRitualEmblem,
        double emblemStartX = 0.56,
        double emblemStartY = 0.56)
    {
        double best = double.NegativeInfinity;
        for (var i = 0; i < shiftedCrops.Count; i++)
        {
            var score = ComputeSpatialRgbNcc(shiftedCrops[i], resizedTemplate, maskStackCount, maskRitualEmblem, emblemStartX, emblemStartY);
            if (score > best)
                best = score;
        }
        return best;
    }

    private static double ScoreSpatialRgbWithGentleShift(
        RawImage region,
        PixelRect cell,
        RawImage resizedTemplate,
        bool maskStackCount,
        bool maskRitualEmblem)
    {
        var crops = BuildShiftedCrops(region, cell, resizedTemplate.Width, resizedTemplate.Height);
        return ScoreSpatialRgbPrecomputed(crops, resizedTemplate, maskStackCount, maskRitualEmblem);
    }

    /// <summary>
    /// Computes mean-centered Spatial RGB NCC with the template composited onto a dark (0,0,0)
    /// background so BOTH the exact silhouette shape AND spatial color layout are preserved.
    /// Masks out the outer 3px gold/slot border, top-left stack count corner, and bottom-right Ritual emblem.
    /// </summary>
    public static double ComputeSpatialRgbNcc(
        RawImage scene,
        RawImage template,
        bool maskStackCountCorner = true,
        bool maskRitualEmblemCorner = true,
        double emblemStartX = 0.56,
        double emblemStartY = 0.56)
    {
        var w = Math.Min(scene.Width, template.Width);
        var h = Math.Min(scene.Height, template.Height);
        var bdr = Math.Min(3, Math.Min(w, h) / 8);

        double sumS = 0, sumT = 0, sumW = 0;
        for (var y = bdr; y < h - bdr; y++)
        {
            for (var x = bdr; x < w - bdr; x++)
            {
                if (maskStackCountCorner && x < w * 0.36 && y < h * 0.30) continue;
                if (maskRitualEmblemCorner && x > w * emblemStartX && y > h * emblemStartY) continue;

                var (sb, sg, sr, _) = scene.GetPixel(x, y);
                var (tb, tg, tr, ta) = template.GetPixel(x, y);
                var af = ta / 255.0;
                sumS += sr + sg + sb;
                sumT += (tr + tg + tb) * af;
                sumW += 3.0;
            }
        }

        if (sumW < 30) return 0;
        var mS = sumS / sumW;
        var mT = sumT / sumW;

        double num = 0, dS = 0, dT = 0;
        for (var y = bdr; y < h - bdr; y++)
        {
            for (var x = bdr; x < w - bdr; x++)
            {
                if (maskStackCountCorner && x < w * 0.36 && y < h * 0.30) continue;
                if (maskRitualEmblemCorner && x > w * emblemStartX && y > h * emblemStartY) continue;

                var (sb, sg, sr, _) = scene.GetPixel(x, y);
                var (tb, tg, tr, ta) = template.GetPixel(x, y);
                var af = ta / 255.0;

                var drs = sr - mS;
                var dgs = sg - mS;
                var dbs = sb - mS;
                var drt = tr * af - mT;
                var dgt = tg * af - mT;
                var dbt = tb * af - mT;

                num += drs * drt + dgs * dgt + dbs * dbt;
                dS += drs * drs + dgs * dgs + dbs * dbs;
                dT += drt * drt + dgt * dgt + dbt * dbt;
            }
        }

        var den = Math.Sqrt(dS * dT);
        return den > 1e-6 ? num / den : 0;
    }

    private double ScoreTemplateMaskedNcc(RawImage crop, double boxAspect, RawImage tmpl)
    {
        var tmplAspect = (double)tmpl.Width / Math.Max(1, tmpl.Height);
        var aspectRatioDiff = Math.Abs(Math.Log(Math.Max(0.1, boxAspect / Math.Max(0.1, tmplAspect))));
        if (aspectRatioDiff > 0.65)
            return double.NegativeInfinity;

        var matchW = _options.TemplateSize;
        var matchH = Math.Clamp((int)Math.Round(_options.TemplateSize / Math.Max(0.25, tmplAspect)), 16, _options.TemplateSize * 3);
        return ComputeMaskedNcc(crop.Resize(matchW, matchH), tmpl.Resize(matchW, matchH), _options.MaskStackCountCorner);
    }

    public static RawImage TrimTransparentBorder(RawImage img, byte alphaThreshold = 32)
    {
        int minX = img.Width, minY = img.Height, maxX = -1, maxY = -1;
        for (var y = 0; y < img.Height; y++)
        {
            for (var x = 0; x < img.Width; x++)
            {
                var (_, _, _, a) = img.GetPixel(x, y);
                if (a >= alphaThreshold)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }
        if (maxX < minX || maxY < minY)
            return img;

        var rect = new PixelRect(minX, minY, maxX - minX + 1, maxY - minY + 1);
        if (rect.Width == img.Width && rect.Height == img.Height)
            return img;
        return img.Crop(rect);
    }

    /// <summary>
    /// Fallback connected-component detector for grid-less scenes / synthetic fixtures.
    /// </summary>
    public List<PixelRect> DetectOccupiedComponentBounds(RawImage region)
    {
        var w = region.Width;
        var h = region.Height;
        var bgLuma = EstimateBackgroundLuma(region);

        const int block = 2;
        var gw = (w + block - 1) / block;
        var gh = (h + block - 1) / block;
        var occ = new bool[gw * gh];

        for (var gy = 0; gy < gh; gy++)
        {
            for (var gx = 0; gx < gw; gx++)
            {
                var x0 = gx * block;
                var y0 = gy * block;
                var x1 = Math.Min(w, x0 + block);
                var y1 = Math.Min(h, y0 + block);

                double sum = 0, sumSq = 0;
                int count = 0;
                for (var y = y0; y < y1; y++)
                {
                    for (var x = x0; x < x1; x++)
                    {
                        var luma = PixelLuma(region, x, y);
                        var diff = Math.Abs(luma - bgLuma);
                        sum += diff;
                        sumSq += diff * diff;
                        count++;
                    }
                }
                var meanDiff = sum / count;
                var std = Math.Sqrt(Math.Max(0, sumSq / count - meanDiff * meanDiff));
                occ[gy * gw + gx] = meanDiff > _options.OccupancyLumaThreshold || std > _options.OccupancyStdDevThreshold;
            }
        }

        // Clear thin horizontal/vertical gold frame lines (runs >= 32px, <= 4px thick)
        for (var gy = 0; gy < gh; gy++)
        {
            int run = 0;
            for (var gx = 0; gx <= gw; gx++)
            {
                bool isLine = gx < gw &&
                              IsGridFramePixel(region, gx * block, gy * block) &&
                              !(IsGridFramePixel(region, gx * block, Math.Max(0, (gy - 2) * block)) &&
                                IsGridFramePixel(region, gx * block, Math.Min(h - 1, (gy + 2) * block)));
                if (isLine) run++;
                else
                {
                    if (run >= 16)
                        for (var k = gx - run; k < gx; k++) occ[gy * gw + k] = false;
                    run = 0;
                }
            }
        }
        for (var gx = 0; gx < gw; gx++)
        {
            int run = 0;
            for (var gy = 0; gy <= gh; gy++)
            {
                bool isLine = gy < gh &&
                              IsGridFramePixel(region, gx * block, gy * block) &&
                              !(IsGridFramePixel(region, Math.Max(0, (gx - 2) * block), gy * block) &&
                                IsGridFramePixel(region, Math.Min(w - 1, (gx + 2) * block), gy * block));
                if (isLine) run++;
                else
                {
                    if (run >= 16)
                        for (var k = gy - run; k < gy; k++) occ[k * gw + gx] = false;
                    run = 0;
                }
            }
        }

        var visited = new bool[gw * gh];
        var boxes = new List<PixelRect>();
        var queue = new Queue<(int X, int Y)>();

        for (var gy = 0; gy < gh; gy++)
        {
            for (var gx = 0; gx < gw; gx++)
            {
                var idx = gy * gw + gx;
                if (!occ[idx] || visited[idx]) continue;

                visited[idx] = true;
                queue.Enqueue((gx, gy));
                int minX = gx, maxX = gx, minY = gy, maxY = gy, cellCount = 0;

                while (queue.Count > 0)
                {
                    var (cx, cy) = queue.Dequeue();
                    cellCount++;
                    if (cx < minX) minX = cx;
                    if (cx > maxX) maxX = cx;
                    if (cy < minY) minY = cy;
                    if (cy > maxY) maxY = cy;

                    TryEnqueue(cx - 1, cy);
                    TryEnqueue(cx + 1, cy);
                    TryEnqueue(cx, cy - 1);
                    TryEnqueue(cx, cy + 1);
                }

                var rect = new PixelRect(
                    minX * block,
                    minY * block,
                    Math.Min(w, (maxX + 1) * block) - minX * block,
                    Math.Min(h, (maxY + 1) * block) - minY * block);

                var areaRatio = (double)(rect.Width * rect.Height) / (w * h);
                if (cellCount >= 64 && rect.Width >= 24 && rect.Height >= 24 && areaRatio < 0.70)
                    boxes.Add(rect);
            }
        }

        return boxes.OrderBy(b => b.Y / 20).ThenBy(b => b.X).ToList();

        void TryEnqueue(int nx, int ny)
        {
            if ((uint)nx >= (uint)gw || (uint)ny >= (uint)gh) return;
            var nIdx = ny * gw + nx;
            if (!occ[nIdx] || visited[nIdx]) return;
            visited[nIdx] = true;
            queue.Enqueue((nx, ny));
        }
    }

    public static double ComputeMaskedNcc(RawImage scene, RawImage template, bool maskStackCountCorner)
    {
        var w = Math.Min(scene.Width, template.Width);
        var h = Math.Min(scene.Height, template.Height);

        double sumW = 0, sumS = 0, sumT = 0;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var wt = PixelWeight(x, y, w, h, template, maskStackCountCorner);
                if (wt <= 0) continue;
                var (sb, sg, sr, _) = scene.GetPixel(x, y);
                var (tb, tg, tr, _) = template.GetPixel(x, y);
                sumW += wt;
                sumS += wt * (0.114 * sb + 0.587 * sg + 0.299 * sr);
                sumT += wt * (0.114 * tb + 0.587 * tg + 0.299 * tr);
            }
        }

        if (sumW < 20) return 0;
        var meanS = sumS / sumW;
        var meanT = sumT / sumW;

        double num = 0, denS = 0, denT = 0;
        double rgbNum = 0, rgbDenS = 0, rgbDenT = 0;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var wt = PixelWeight(x, y, w, h, template, maskStackCountCorner);
                if (wt <= 0) continue;
                var (sb, sg, sr, _) = scene.GetPixel(x, y);
                var (tb, tg, tr, _) = template.GetPixel(x, y);
                var ds = (0.114 * sb + 0.587 * sg + 0.299 * sr) - meanS;
                var dt = (0.114 * tb + 0.587 * tg + 0.299 * tr) - meanT;
                num += wt * ds * dt;
                denS += wt * ds * ds;
                denT += wt * dt * dt;
                rgbNum += wt * (sr * tr + sg * tg + sb * tb);
                rgbDenS += wt * (sr * sr + sg * sg + sb * sb);
                rgbDenT += wt * (tr * tr + tg * tg + tb * tb);
            }
        }

        var denom = Math.Sqrt(denS * denT);
        var lumaNcc = denom > 1e-6 ? num / denom : 0;
        var rgbDenom = Math.Sqrt(rgbDenS * rgbDenT);
        var rgbSim = rgbDenom > 1e-6 ? rgbNum / rgbDenom : 0;
        return 0.65 * lumaNcc + 0.35 * rgbSim;
    }

    private static bool IsGridFramePixel(RawImage img, int x, int y)
    {
        var (b, g, r, _) = img.GetPixel(Math.Clamp(x, 0, img.Width - 1), Math.Clamp(y, 0, img.Height - 1));
        return r > 110 && g > 85 && b < 105 && r >= g && (r - g) < 50 && (g - b) > 18 && (r - b) > 35;
    }

    private static double PixelLuma(RawImage img, int x, int y)
    {
        var idx = (y * img.Width + x) * 4;
        return 0.114 * img.Pixels[idx] + 0.587 * img.Pixels[idx + 1] + 0.299 * img.Pixels[idx + 2];
    }

    private static double PixelWeight(int x, int y, int w, int h, RawImage template, bool maskStackCountCorner)
    {
        var (_, _, _, a) = template.GetPixel(x, y);
        if (a < 128) return 0;

        var borderX = Math.Max(2, (int)(w * 0.04));
        var borderY = Math.Max(2, (int)(h * 0.04));
        if (x < borderX || y < borderY || x >= w - borderX || y >= h - borderY)
            return 0.20;

        if (maskStackCountCorner && x < w * 0.36 && y < h * 0.30)
            return 0.05;

        if (maskStackCountCorner && x > w * 0.60 && y > h * 0.60)
            return 0.05;

        return 1.0;
    }

    private static (double Mean, double StdDev) ComputeImageStats(RawImage img)
    {
        double sum = 0, sumSq = 0;
        int n = 0;
        var step = Math.Max(1, (img.Width * img.Height) / 4000);
        var total = img.Width * img.Height;
        for (var i = 0; i < total; i += step)
        {
            var pi = i * 4;
            var luma = 0.114 * img.Pixels[pi] + 0.587 * img.Pixels[pi + 1] + 0.299 * img.Pixels[pi + 2];
            sum += luma;
            sumSq += luma * luma;
            n++;
        }
        var mean = sum / Math.Max(1, n);
        var std = Math.Sqrt(Math.Max(0, sumSq / Math.Max(1, n) - mean * mean));
        return (mean, std);
    }

    private static double EstimateBackgroundLuma(RawImage img)
    {
        var samples = new List<double>(512);
        var step = Math.Max(1, (img.Width * img.Height) / 500);
        var total = img.Width * img.Height;
        for (var i = 0; i < total; i += step)
        {
            var pi = i * 4;
            samples.Add(0.114 * img.Pixels[pi] + 0.587 * img.Pixels[pi + 1] + 0.299 * img.Pixels[pi + 2]);
        }
        samples.Sort();
        return samples[Math.Clamp(samples.Count / 4, 0, Math.Max(0, samples.Count - 1))];
    }
}
