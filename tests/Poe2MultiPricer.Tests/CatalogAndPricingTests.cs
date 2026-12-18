using System.Text.Json;
using Poe2MultiPricer.Core.Catalog;
using Poe2MultiPricer.Core.Models;
using Poe2MultiPricer.Core.Pricing;
using Xunit;

namespace Poe2MultiPricer.Tests;

public sealed class CatalogAndPricingTests
{
    [Fact]
    public void PoeNinjaClient_RejectsUnapprovedHostAndHttp()
    {
        PoeNinjaClient.EnsureApprovedUri(new Uri("https://poe.ninja/poe2/api/economy/exchange/current/overview?league=Standard&type=Ritual"));
        Assert.Throws<InvalidOperationException>(() =>
            PoeNinjaClient.EnsureApprovedUri(new Uri("http://poe.ninja/poe2/api/data/index-state")));
        Assert.Throws<InvalidOperationException>(() =>
            PoeNinjaClient.EnsureApprovedUri(new Uri("https://evil.example.com/poe2/api")));
        Assert.Throws<InvalidOperationException>(() =>
            PoeNinjaClient.EnsureApprovedUri(new Uri("https://www.pathofexile.com/api/trade2/data/static")));
    }

    [Fact]
    public void ParseExchangeOverview_ParsesRatesAndIgnoresImageUrls()
    {
        const string json = """
        {
          "core": {
            "primary": "divine",
            "secondary": "chaos",
            "rates": { "chaos": 18.86, "exalted": 272.7 }
          },
          "lines": [
            { "id": "omen-of-chance", "primaryValue": 7.04, "volumePrimaryValue": 1630 }
          ],
          "items": [
            {
              "id": "omen-of-chance",
              "name": "Omen of Chance",
              "category": "Ritual",
              "detailsId": "omen-of-chance",
              "image": "https://assets.poe.ninja/should-be-ignored.webp"
            }
          ]
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var snap = new PriceSnapshot { League = "Conquerors of Wraeclast", FetchedAtUtc = DateTimeOffset.UtcNow };
        PoeNinjaClient.ParseExchangeOverview(doc.RootElement, "Ritual", snap);

        Assert.Equal("divine", snap.PrimaryUnit);
        Assert.Equal(18.86, snap.RatesFromPrimary["chaos"], precision: 2);
        Assert.Single(snap.Entries);
        Assert.Equal(7.04, snap.Entries[0].PrimaryValue);
        Assert.Equal("Omen of Chance", snap.Entries[0].Name);
    }

    [Fact]
    public void PriceMatcher_DistinguishesMissingFromZero_AndRejectsVariantSpecificUniques()
    {
        var now = DateTimeOffset.UtcNow;
        var snap = new PriceSnapshot
        {
            League = "Standard",
            FetchedAtUtc = now,
            PrimaryUnit = "divine",
            RatesFromPrimary = new() { ["divine"] = 1.0, ["chaos"] = 20.0 },
            Entries = new()
            {
                new PriceEntry { Id = "zero-item", Name = "Zero Item", Category = "Currency", PrimaryValue = 0.0, PrimaryUnit = "divine" },
                new PriceEntry { Id = "missing-item", Name = "Missing Item", Category = "Currency", PrimaryValue = null, PrimaryUnit = "divine" },
                new PriceEntry { Id = "variant-unique", Name = "Variant Unique", Category = "Unique", PrimaryValue = 5.0, PrimaryUnit = "divine", IsVariantSpecific = true },
                new PriceEntry { Id = "omen-of-chance", Name = "Omen of Chance", Category = "Ritual", PrimaryValue = 2.0, PrimaryUnit = "divine" }
            }
        };

        var matcher = new PriceMatcher();
        var staleAfter = TimeSpan.FromMinutes(30);

        var zeroQuote = matcher.Match(new CatalogItem { Id = "zero-item", Name = "Zero Item", Category = "Currency" }, snap, PriceDisplayUnit.Divine, staleAfter, now);
        Assert.NotNull(zeroQuote);
        Assert.Equal(0.0, zeroQuote!.Amount);

        var missingQuote = matcher.Match(new CatalogItem { Id = "missing-item", Name = "Missing Item", Category = "Currency" }, snap, PriceDisplayUnit.Divine, staleAfter, now);
        Assert.Null(missingQuote);

        var variantQuote = matcher.Match(new CatalogItem { Id = "variant-unique", Name = "Variant Unique", Category = "Unique", IsUnique = true }, snap, PriceDisplayUnit.Divine, staleAfter, now);
        Assert.Null(variantQuote);

        var chaosQuote = matcher.Match(new CatalogItem { Id = "omen-of-chance", Name = "Omen of Chance", Category = "Ritual" }, snap, PriceDisplayUnit.Chaos, staleAfter, now);
        Assert.NotNull(chaosQuote);
        Assert.Equal(40.0, chaosQuote!.Amount, precision: 2);
        Assert.Equal("chaos", chaosQuote.Unit);
    }

    [Fact]
    public void PriceMatcher_MarksStaleDataAndFallsBackWhenRateMissing()
    {
        var oldTime = DateTimeOffset.UtcNow.AddHours(-3);
        var snap = new PriceSnapshot
        {
            League = "Standard",
            FetchedAtUtc = oldTime,
            PrimaryUnit = "divine",
            RatesFromPrimary = new(), // No exalted rate!
            Entries = new()
            {
                new PriceEntry { Id = "divine", Name = "Divine Orb", Category = "Currency", PrimaryValue = 1.0, PrimaryUnit = "divine" }
            }
        };

        var matcher = new PriceMatcher();
        var quote = matcher.Match(
            new CatalogItem { Id = "divine", Name = "Divine Orb", Category = "Currency" },
            snap,
            PriceDisplayUnit.Exalted,
            TimeSpan.FromMinutes(30),
            DateTimeOffset.UtcNow);

        Assert.NotNull(quote);
        Assert.True(quote!.IsStale);
        Assert.Equal("divine", quote.Unit); // Did NOT guess exalted conversion rate
        Assert.Contains("*", quote.FormatBadgeText());
    }

    [Fact]
    public void ParseStashItemOverview_IgnoresIcons_SkipsCorrupted_AndMatchesNormalBaseType()
    {
        const string json = """
        {
          "core": {
            "primary": "divine",
            "rates": { "chaos": 18.86, "exalted": 272.7 }
          },
          "lines": [
            {
              "id": 572,
              "detailsId": "tabula-rasa-runeforged-garment",
              "name": "Tabula Rasa",
              "baseType": "Runeforged Garment",
              "icon": "https://web.poecdn.com/should-be-ignored-at-runtime.png",
              "primaryValue": 20.0,
              "corrupted": false
            },
            {
              "id": 139,
              "detailsId": "tabula-rasa-garment",
              "name": "Tabula Rasa",
              "baseType": "Garment",
              "icon": "https://web.poecdn.com/should-be-ignored-at-runtime.png",
              "primaryValue": 0.51,
              "corrupted": false
            },
            {
              "id": 999,
              "detailsId": "tabula-rasa-corrupted",
              "name": "Tabula Rasa",
              "baseType": "Garment",
              "primaryValue": 99.0,
              "corrupted": true
            },
            {
              "id": 1,
              "detailsId": "ambig-a",
              "name": "Twin Unique",
              "baseType": "Gold Ring",
              "primaryValue": 1.0,
              "corrupted": false
            },
            {
              "id": 2,
              "detailsId": "ambig-b",
              "name": "Twin Unique",
              "baseType": "Gold Ring",
              "primaryValue": 5.0,
              "corrupted": false
            }
          ]
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var now = DateTimeOffset.UtcNow;
        var snap = new PriceSnapshot { League = "Conquerors of Wraeclast", FetchedAtUtc = now };
        PoeNinjaClient.ParseStashItemOverview(doc.RootElement, snap);

        // Corrupted entry skipped -> 4 entries remain
        Assert.Equal(4, snap.Entries.Count);

        var matcher = new PriceMatcher();
        var tabula = new CatalogItem
        {
            Id = "unique-armour-tabula-rasa-garment",
            Name = "Tabula Rasa",
            BaseType = "Garment",
            Category = "Unique",
            IsUnique = true
        };
        var tabulaQuote = matcher.Match(tabula, snap, PriceDisplayUnit.Divine, TimeSpan.FromMinutes(30), now);
        Assert.NotNull(tabulaQuote);
        Assert.Equal(0.51, tabulaQuote!.Amount, precision: 2);
        Assert.Equal("name+baseType+category", tabulaQuote.MatchedBy);

        var twin = new CatalogItem
        {
            Id = "unique-accessory-twin-unique-gold-ring",
            Name = "Twin Unique",
            BaseType = "Gold Ring",
            Category = "Unique",
            IsUnique = true
        };
        // Duplicate uncorrupted (name, baseType) -> marked variant-specific -> rejected!
        Assert.Null(matcher.Match(twin, snap, PriceDisplayUnit.Divine, TimeSpan.FromMinutes(30), now));
    }
}
