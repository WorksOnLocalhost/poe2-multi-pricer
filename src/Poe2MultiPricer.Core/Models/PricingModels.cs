using System.Text.Json.Serialization;

namespace Poe2MultiPricer.Core.Models;

public enum PriceDisplayUnit
{
    Auto,
    Divine,
    Chaos,
    Exalted
}

public sealed class PriceSnapshot
{
    [JsonPropertyName("league")]
    public string League { get; set; } = string.Empty;

    [JsonPropertyName("fetchedAtUtc")]
    public DateTimeOffset FetchedAtUtc { get; set; }

    [JsonPropertyName("primaryUnit")]
    public string PrimaryUnit { get; set; } = "divine";

    /// <summary>
    /// Units of key currency per 1 primaryUnit (e.g., chaos: 18.86 means 1 divine = 18.86 chaos).
    /// Populated only from verified poe.ninja `core.rates` fields.
    /// </summary>
    [JsonPropertyName("ratesFromPrimary")]
    public Dictionary<string, double> RatesFromPrimary { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("entries")]
    public List<PriceEntry> Entries { get; set; } = new();

    [JsonPropertyName("sourceNote")]
    public string? SourceNote { get; set; }

    public bool IsStale(TimeSpan maxAge, DateTimeOffset nowUtc) =>
        (nowUtc - FetchedAtUtc) > maxAge;
}

public sealed class PriceEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("baseType")]
    public string? BaseType { get; set; }

    [JsonPropertyName("category")]
    public string Category { get; set; } = string.Empty;

    [JsonPropertyName("detailsId")]
    public string? DetailsId { get; set; }

    [JsonPropertyName("primaryValue")]
    public double? PrimaryValue { get; set; }

    [JsonPropertyName("primaryUnit")]
    public string PrimaryUnit { get; set; } = "divine";

    [JsonPropertyName("isVariantSpecific")]
    public bool IsVariantSpecific { get; set; }

    [JsonPropertyName("volumePrimaryValue")]
    public double? VolumePrimaryValue { get; set; }
}

public sealed record PriceQuote(
    double Amount,
    string Unit,
    bool IsStale,
    string League,
    string MatchedBy,
    int Quantity = 1,
    bool IsRowTotal = false)
{
    public string FormatBadgeText()
    {
        var amountStr = Amount >= 100
            ? Amount.ToString("0")
            : Amount >= 10
                ? Amount.ToString("0.#")
                : Amount >= 1
                    ? Amount.ToString("0.##")
                    : Amount.ToString("0.###");

        var unitShort = Unit.ToLowerInvariant() switch
        {
            "divine" => "div",
            "chaos" => "c",
            "exalted" => "ex",
            _ => Unit.ToLowerInvariant()
        };

        var prefix = IsRowTotal ? "Σ " : string.Empty;
        var stale = IsStale ? " *" : string.Empty;
        return $"{prefix}{amountStr} {unitShort}{stale}";
    }
}
