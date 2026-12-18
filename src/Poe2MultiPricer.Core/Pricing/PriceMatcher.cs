using Poe2MultiPricer.Core.Catalog;
using Poe2MultiPricer.Core.Models;

namespace Poe2MultiPricer.Core.Pricing;

/// <summary>
/// Matches recognized CatalogItems against a league PriceSnapshot using:
///   1) Explicit ID mapping (if configured)
///   2) Exact (id, category) match
///   3) Unambiguous exact normalized (name, category) match
/// Never uses fuzzy name matching alone. Rejects variant-specific entries for generic uniques.
/// Distinguishes missing prices (returns null) from zero.
/// </summary>
public sealed class PriceMatcher
{
    public PriceQuote? Match(
        CatalogItem item,
        PriceSnapshot? snapshot,
        PriceDisplayUnit requestedUnit,
        TimeSpan staleAfter,
        DateTimeOffset nowUtc,
        IReadOnlyDictionary<string, string>? explicitIdMappings = null,
        int quantity = 1,
        bool multiplyByQuantity = false)
    {
        if (snapshot is null || snapshot.Entries.Count == 0)
            return null;

        PriceEntry? entry = null;
        string matchedBy = string.Empty;

        // 1) Explicit ID mapping
        if (explicitIdMappings is not null && explicitIdMappings.TryGetValue(item.Id, out var mappedId))
        {
            var mappedMatches = snapshot.Entries
                .Where(e => string.Equals(e.Id, mappedId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (mappedMatches.Count == 1)
            {
                entry = mappedMatches[0];
                matchedBy = "explicit-id-map";
            }
        }

        // 2) Exact (id, category)
        if (entry is null)
        {
            var idCatMatches = snapshot.Entries
                .Where(e => string.Equals(e.Id, item.Id, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(e.Category, item.Category, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (idCatMatches.Count == 1)
            {
                entry = idCatMatches[0];
                matchedBy = "id+category";
            }
        }

        // 3) For uniques with a known baseType, match exact normalized (name, baseType, category)
        // so normal bases are never confused with Runemastered/Runeforged variants.
        if (entry is null && item.IsUnique && !string.IsNullOrWhiteSpace(item.BaseType))
        {
            var normItemName = CatalogLoader.NormalizeName(item.Name);
            var normBaseType = CatalogLoader.NormalizeName(item.BaseType);
            var uniqueBaseMatches = snapshot.Entries
                .Where(e => string.Equals(e.Category, item.Category, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(CatalogLoader.NormalizeName(e.Name), normItemName, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(CatalogLoader.NormalizeName(e.BaseType ?? string.Empty), normBaseType, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (uniqueBaseMatches.Count == 1)
            {
                entry = uniqueBaseMatches[0];
                matchedBy = "name+baseType+category";
            }
        }

        // 4) Unambiguous exact normalized (name, category)
        if (entry is null)
        {
            var normItemName = CatalogLoader.NormalizeName(item.Name);
            var nameCatMatches = snapshot.Entries
                .Where(e => string.Equals(CatalogLoader.NormalizeName(e.Name), normItemName, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(e.Category, item.Category, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (nameCatMatches.Count == 1)
            {
                entry = nameCatMatches[0];
                matchedBy = "name+category";
            }
        }

        // 5) Fallback only if exact normalized name is globally unique across snapshot entries
        if (entry is null)
        {
            var normItemName = CatalogLoader.NormalizeName(item.Name);
            var nameMatches = snapshot.Entries
                .Where(e => string.Equals(CatalogLoader.NormalizeName(e.Name), normItemName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (nameMatches.Count == 1 && !item.IsUnique)
            {
                entry = nameMatches[0];
                matchedBy = "exact-unique-name";
            }
        }

        if (entry is null)
            return null;

        // Leave variant-specific uniques unpriced when only a generic unique is recognized.
        if (item.IsUnique && entry.IsVariantSpecific)
            return null;

        // Distinguish missing price from explicit zero.
        if (!entry.PrimaryValue.HasValue || double.IsNaN(entry.PrimaryValue.Value) || double.IsInfinity(entry.PrimaryValue.Value))
            return null;

        var rawAmount = entry.PrimaryValue.Value;
        var baseUnit = string.IsNullOrWhiteSpace(entry.PrimaryUnit) ? snapshot.PrimaryUnit : entry.PrimaryUnit;
        var (converted, finalUnit) = ConvertUnit(rawAmount, baseUnit, requestedUnit, snapshot.RatesFromPrimary);

        var effectiveQty = multiplyByQuantity && quantity > 0 ? quantity : 1;
        var isRowTotal = multiplyByQuantity && quantity > 1;
        var isStale = snapshot.IsStale(staleAfter, nowUtc);

        return new PriceQuote(
            Amount: converted * effectiveQty,
            Unit: finalUnit,
            IsStale: isStale,
            League: snapshot.League,
            MatchedBy: matchedBy,
            Quantity: effectiveQty,
            IsRowTotal: isRowTotal);
    }

    private static (double Amount, string Unit) ConvertUnit(
        double primaryAmount,
        string primaryUnit,
        PriceDisplayUnit requestedUnit,
        IReadOnlyDictionary<string, double> ratesFromPrimary)
    {
        if (requestedUnit == PriceDisplayUnit.Auto)
        {
            if (primaryAmount >= 0.8)
                return (primaryAmount, primaryUnit);

            if (ratesFromPrimary.TryGetValue("chaos", out var chaosRate) && chaosRate > 0)
            {
                var chaosVal = primaryAmount * chaosRate;
                if (chaosVal >= 0.5)
                    return (chaosVal, "chaos");
            }
            if (ratesFromPrimary.TryGetValue("exalted", out var exRate) && exRate > 0)
            {
                return (primaryAmount * exRate, "exalted");
            }
            return (primaryAmount, primaryUnit);
        }

        var targetName = requestedUnit switch
        {
            PriceDisplayUnit.Divine => "divine",
            PriceDisplayUnit.Chaos => "chaos",
            PriceDisplayUnit.Exalted => "exalted",
            _ => primaryUnit
        };

        if (string.Equals(targetName, primaryUnit, StringComparison.OrdinalIgnoreCase))
            return (primaryAmount, primaryUnit);

        // Only convert using verified snapshot rates; otherwise label the available unit instead of guessing.
        if (ratesFromPrimary.TryGetValue(targetName, out var targetRate) && targetRate > 0)
            return (primaryAmount * targetRate, targetName);

        return (primaryAmount, primaryUnit);
    }
}
