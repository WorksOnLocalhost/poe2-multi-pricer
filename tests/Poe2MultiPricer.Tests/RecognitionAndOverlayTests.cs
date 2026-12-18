using Poe2MultiPricer.Core.Catalog;
using Poe2MultiPricer.Core.Dpi;
using Poe2MultiPricer.Core.Imaging;
using Poe2MultiPricer.Core.Models;
using Poe2MultiPricer.Core.Preview;
using Poe2MultiPricer.Core.Recognition;
using Poe2MultiPricer.Core.Scan;
using Xunit;

namespace Poe2MultiPricer.Tests;

public sealed class RecognitionAndOverlayTests
{
    private static RawImage MakeSyntheticIcon(int w, int h, string pattern)
    {
        var img = new RawImage(w, h);
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                switch (pattern)
                {
                    case "divine":
                        var dx = x - w / 2.0;
                        var dy = y - h / 2.0;
                        var dist = Math.Sqrt(dx * dx + dy * dy);
                        if (dist < w * 0.36)
                            img.SetPixel(x, y, 240, 200, 70, 255);
                        if (dist < w * 0.16)
                            img.SetPixel(x, y, 255, 250, 220, 255);
                        break;
                    case "omen":
                        if (Math.Abs(x - w / 2) + Math.Abs(y - h / 2) < w * 0.38)
                            img.SetPixel(x, y, 190, 60, 210, 255);
                        if (y > h * 0.4 && y < h * 0.6 && x > w * 0.25 && x < w * 0.75)
                            img.SetPixel(x, y, 255, 220, 255, 255);
                        break;
                    case "tall_unique":
                        if (x >= w * 0.25 && x <= w * 0.75 && y >= h * 0.08 && y <= h * 0.92)
                            img.SetPixel(x, y, 195, 110, 40, 255);
                        if (x >= w * 0.42 && x <= w * 0.58 && y >= h * 0.15 && y <= h * 0.85)
                            img.SetPixel(x, y, 250, 210, 120, 255);
                        break;
                }
            }
        }
        return img;
    }

    private static void Blit(RawImage dst, RawImage src, int ox, int oy)
    {
        for (var y = 0; y < src.Height; y++)
            for (var x = 0; x < src.Width; x++)
            {
                var (b, g, r, a) = src.GetPixel(x, y);
                if (a > 0) dst.BlendPixel(ox + x, oy + y, r, g, b, a);
            }
    }

    private static LoadedCatalog BuildSyntheticCatalog(bool includeAmbiguousDuplicate = false)
    {
        var divineImg = MakeSyntheticIcon(48, 48, "divine");
        var omenImg = MakeSyntheticIcon(48, 48, "omen");
        var tallImg = MakeSyntheticIcon(48, 120, "tall_unique");

        var divineItem = new CatalogItem { Id = "divine", Name = "Divine Orb", NormalizedName = "divine orb", Category = "Currency", GridWidth = 1, GridHeight = 1 };
        var omenItem = new CatalogItem { Id = "omen-of-chance", Name = "Omen of Chance", NormalizedName = "omen of chance", Category = "Ritual", GridWidth = 1, GridHeight = 1 };
        var tallItem = new CatalogItem { Id = "tall-unique", Name = "Solaris Blade", NormalizedName = "solaris blade", Category = "Unique", IsUnique = true, GridWidth = 1, GridHeight = 3 };

        var items = new List<CatalogItem> { divineItem, omenItem, tallItem };
        var templates = new Dictionary<string, RawImage>
        {
            [divineItem.Id] = divineImg,
            [omenItem.Id] = omenImg,
            [tallItem.Id] = tallImg
        };

        if (includeAmbiguousDuplicate)
        {
            var dupItem = new CatalogItem
            {
                Id = "omen-twin",
                Name = "Omen Twin",
                NormalizedName = "omen twin",
                Category = "Ritual",
                Recognition = new RecognitionMetadata { Enabled = true, AmbiguousGroup = "omen-purple-diamond" }
            };
            omenItem.Recognition = new RecognitionMetadata { Enabled = true, AmbiguousGroup = "omen-purple-diamond" };
            items.Add(dupItem);
            templates[dupItem.Id] = MakeSyntheticIcon(48, 48, "omen");
        }

        var byName = items.GroupBy(i => i.NormalizedName).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        return new LoadedCatalog(new ItemCatalog { SchemaVersion = 1, Items = items }, ".", templates, items, byName, 0);
    }

    [Fact]
    public void RitualRecognizer_WrongScreenProducesNoBadges()
    {
        var bright = new RawImage(300, 200);
        bright.FillRect(new PixelRect(0, 0, 300, 200), 210, 210, 215, 255);

        var rec = new RitualRecognizer();
        var res = rec.Recognize(bright, BuildSyntheticCatalog());
        Assert.False(res.IsValidPanel);
        Assert.Empty(res.RecognizedItems);
    }

    [Fact]
    public void RitualRecognizer_MultiCellItemGetsOneBadge_AndMatchesWithStackCornerOverlay()
    {
        var scene = new RawImage(320, 200);
        scene.FillRect(new PixelRect(0, 0, 320, 200), 16, 16, 20, 255);

        var catalog = BuildSyntheticCatalog();
        // 1x1 Divine with simulated white stack count in top-left corner
        var divine = catalog.TemplatesByItemId["divine"];
        Blit(scene, divine, 24, 24);
        scene.FillRect(new PixelRect(26, 26, 12, 10), 255, 255, 255, 255);

        // 1x1 Omen
        Blit(scene, catalog.TemplatesByItemId["omen-of-chance"], 108, 24);

        // 1x3 tall multi-cell unique
        Blit(scene, catalog.TemplatesByItemId["tall-unique"], 210, 24);

        var rec = new RitualRecognizer();
        var result = rec.Recognize(scene, catalog);

        Assert.True(result.IsValidPanel);
        Assert.Equal(3, result.RecognizedItems.Count);
        Assert.Single(result.RecognizedItems, i => i.Item.Id == "divine");
        Assert.Single(result.RecognizedItems, i => i.Item.Id == "omen-of-chance");
        Assert.Single(result.RecognizedItems, i => i.Item.Id == "tall-unique");
    }

    [Fact]
    public void RitualRecognizer_SuppressesAmbiguousIdenticalIcons()
    {
        var scene = new RawImage(220, 140);
        scene.FillRect(new PixelRect(0, 0, 220, 140), 16, 16, 20, 255);

        var catalog = BuildSyntheticCatalog(includeAmbiguousDuplicate: true);
        Blit(scene, catalog.TemplatesByItemId["omen-of-chance"], 30, 30);

        var rec = new RitualRecognizer();
        var result = rec.Recognize(scene, catalog);

        Assert.True(result.IsValidPanel);
        Assert.Empty(result.RecognizedItems);
        Assert.Equal(1, result.SkippedAmbiguousCount);
    }

    [Fact]
    public async Task ExpeditionRecognizer_SkipsClippedRowsAndHandlesTotalsOnlyWhenConfident()
    {
        var fakeOcr = new FakeOcrEngine(new[]
        {
            new OcrLine("Divine Orb", new PixelRect(10, 0, 120, 18), 0.95),     // Clipped top edge -> skip!
            new OcrLine("3x Divine Orb", new PixelRect(10, 30, 140, 22), 0.95), // Valid with confident qty=3
            new OcrLine("Omen of Chance", new PixelRect(10, 62, 140, 22), 0.95),// Valid qty=1
            new OcrLine("Omen of Chance", new PixelRect(10, 106, 140, 20), 0.9) // Clipped bottom edge -> skip!
        });

        var catalog = BuildSyntheticCatalog();
        var prices = new PriceSnapshot
        {
            League = "Standard",
            FetchedAtUtc = DateTimeOffset.UtcNow,
            PrimaryUnit = "divine",
            RatesFromPrimary = new() { ["divine"] = 1.0, ["chaos"] = 20.0 },
            Entries = new()
            {
                new PriceEntry { Id = "divine", Name = "Divine Orb", Category = "Currency", PrimaryValue = 1.0, PrimaryUnit = "divine" },
                new PriceEntry { Id = "omen-of-chance", Name = "Omen of Chance", Category = "Ritual", PrimaryValue = 2.0, PrimaryUnit = "divine" }
            }
        };

        var scene = new RawImage(300, 120);
        var settings = new AppSettings { ShowExpeditionRowTotals = true, PriceDisplayUnit = PriceDisplayUnit.Divine };
        var controller = new ScanController(new RitualRecognizer(), new ExpeditionRecognizer(fakeOcr));

        var scan = await controller.RunSingleScanAsync(scene, catalog, prices, settings, PanelKind.ExpeditionRuneshape, prices.FetchedAtUtc);
        Assert.NotNull(scan);
        Assert.Equal(PanelKind.ExpeditionRuneshape, scan!.DetectedPanel);
        Assert.Equal(2, scan.Badges.Count);
        Assert.Equal(3.0, scan.Badges[0].Quote.Amount);
        Assert.True(scan.Badges[0].Quote.IsRowTotal);
        Assert.StartsWith("Σ ", scan.Badges[0].DisplayText);
        Assert.Equal(2.0, scan.Badges[1].Quote.Amount);
        Assert.False(scan.Badges[1].Quote.IsRowTotal);
    }

    [Fact]
    public async Task ExpeditionRecognizer_HandlesOcrConfusedQuantity_CurlyApostrophe_AndUniqueVariants()
    {
        var jeweller = new CatalogItem
        {
            Id = "greater-jewellers-orb",
            Name = "Greater Jeweller's Orb",
            NormalizedName = CatalogLoader.NormalizeName("Greater Jeweller's Orb"),
            Category = "Currency"
        };
        var uniqueBase = new CatalogItem
        {
            Id = "unique-armour-crown-of-thorns-twig-circlet",
            Name = "Crown of Thorns",
            NormalizedName = "crown of thorns",
            Category = "Unique",
            IsUnique = true,
            BaseType = "Twig Circlet"
        };
        var uniqueVar = new CatalogItem
        {
            Id = "unique-armour-crown-of-thorns-runemastered-twig-circlet",
            Name = "Crown of Thorns",
            NormalizedName = "crown of thorns",
            Category = "Unique",
            IsUnique = true,
            BaseType = "Runemastered Twig Circlet"
        };

        var items = new List<CatalogItem> { jeweller, uniqueBase, uniqueVar };
        var byName = items.GroupBy(i => i.NormalizedName).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var catalog = new LoadedCatalog(new ItemCatalog { Items = items }, ".", new(), items, byName, 0);

        var ocr = new FakeOcrEngine(new[]
        {
            new OcrLine("IX Greater Jeweller's Orb", new PixelRect(20, 20, 200, 20), 0.9),
            new OcrLine("2x Greater Jeweller\u2019s Orb", new PixelRect(20, 50, 200, 20), 0.9),
            new OcrLine("1x Crown of Thorns", new PixelRect(20, 80, 180, 20), 0.9),
        });

        var rec = new ExpeditionRecognizer(ocr);
        var res = await rec.RecognizeAsync(new RawImage(300, 140), catalog);

        Assert.Equal(3, res.RecognizedItems.Count);
        Assert.Equal("greater-jewellers-orb", res.RecognizedItems[0].Item.Id);
        Assert.Equal(1, res.RecognizedItems[0].Quantity);
        Assert.False(res.RecognizedItems[0].QuantityConfident); // OCR-corrected "IX" -> unit price only

        Assert.Equal("greater-jewellers-orb", res.RecognizedItems[1].Item.Id);
        Assert.Equal(2, res.RecognizedItems[1].Quantity);
        Assert.True(res.RecognizedItems[1].QuantityConfident);

        Assert.Equal("Twig Circlet", res.RecognizedItems[2].Item.BaseType);
    }

    [Fact]
    public void CoordinateMapper_AppliesOriginAndDpiScale()
    {
        var dip = CoordinateMapper.LocalPixelToOverlayDip(
            localItemBounds: new PixelRect(30, 60, 90, 45),
            captureRegionScreenPixels: new PixelRect(150, 300, 600, 400),
            dpiScaleX: 1.5,
            dpiScaleY: 1.5);

        Assert.Equal(120, dip.Left, precision: 2);
        Assert.Equal(240, dip.Top, precision: 2);
        Assert.Equal(60, dip.Width, precision: 2);
        Assert.Equal(30, dip.Height, precision: 2);
    }

    [Fact]
    public async Task OfflinePreviewRenderer_ProducesAnnotatedImageWithoutNetworking()
    {
        var scene = new RawImage(260, 160);
        scene.FillRect(new PixelRect(0, 0, 260, 160), 16, 16, 20, 255);
        var catalog = BuildSyntheticCatalog();
        Blit(scene, catalog.TemplatesByItemId["divine"], 24, 24);

        var prices = new PriceSnapshot
        {
            League = "Fixture League",
            FetchedAtUtc = DateTimeOffset.UtcNow,
            PrimaryUnit = "divine",
            RatesFromPrimary = new() { ["divine"] = 1.0, ["chaos"] = 20.0 },
            Entries = new()
            {
                new PriceEntry { Id = "divine", Name = "Divine Orb", Category = "Currency", PrimaryValue = 1.0, PrimaryUnit = "divine" }
            }
        };

        var (result, annotated) = await OfflinePreviewRenderer.RenderAsync(
            scene, catalog, prices, new AppSettings { LivePricingEnabled = false });

        Assert.Equal(PanelKind.RitualFavours, result.DetectedPanel);
        Assert.Single(result.Badges);
        var pngBytes = annotated.EncodePng();
        var roundTrip = RawImage.DecodePng(pngBytes);
        Assert.Equal(260, roundTrip.Width);
        Assert.Equal(160, roundTrip.Height);
    }

    [Fact]
    public void RitualRecognizer_DetectsRegularGridLinesAndIgnoresBorderNoise()
    {
        // Build a synthetic 6x5 dark grid (pitch = 50px) with thin gray grid lines
        var grid = new RawImage(340, 290);
        grid.FillRect(new PixelRect(0, 0, 340, 290), 6, 6, 8, 255);
        for (var c = 0; c <= 6; c++)
            grid.FillRect(new PixelRect(20 + c * 50, 20, 1, 251), 36, 36, 40, 255);
        for (var r = 0; r <= 5; r++)
            grid.FillRect(new PixelRect(20, 20 + r * 50, 301, 1), 36, 36, 40, 255);

        // Add decorative border noise on the far left edge
        grid.FillRect(new PixelRect(0, 60, 14, 180), 140, 90, 40, 255);

        var ok = RitualRecognizer.TryDetectRegularGrid(grid, out var cols, out var rows);
        Assert.True(ok);
        Assert.True(cols.Count >= 6);
        Assert.True(rows.Count >= 5);
        Assert.InRange(cols[0].Size, 48, 52);
        Assert.InRange(rows[0].Size, 48, 52);
    }

    private sealed class FakeOcrEngine(IReadOnlyList<OcrLine> lines) : IOcrEngine
    {
        public Task<IReadOnlyList<OcrLine>> RecognizeLinesAsync(RawImage image, CancellationToken cancellationToken = default) =>
            Task.FromResult(lines);
    }
}
