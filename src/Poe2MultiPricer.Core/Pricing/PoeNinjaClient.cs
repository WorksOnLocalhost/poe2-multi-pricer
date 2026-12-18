using System.Net;
using System.Text.Json;
using Poe2MultiPricer.Core.Models;

namespace Poe2MultiPricer.Core.Pricing;

/// <summary>
/// Read-only HTTP client strictly restricted to verified poe.ninja PoE 2 economy endpoints.
/// Verified endpoints (2026-12):
///   - GET https://poe.ninja/poe2/api/data/index-state
///   - GET https://poe.ninja/poe2/api/economy/exchange/current/overview?league={league}&type={type}
///   - GET https://poe.ninja/poe2/api/economy/stash/current/item/overview?league={league}&type={type}
///
/// NOTE: Image/icon URLs in poe.ninja responses are intentionally ignored at runtime.
/// Redirects to hosts outside poe.ninja are rejected.
/// </summary>
public sealed class PoeNinjaClient : IPoeNinjaClient, IDisposable
{
    private const string ApprovedHost = "poe.ninja";

    public static readonly string[] VerifiedExchangeTypes =
    {
        "Currency",
        "Fragments",
        "Ritual",
        "Expedition",
        "Runes",
        "Essences",
        "Delirium",
        "Breach",
        "Abyss",
        "Verisium",
        "Forgemarks",
        "UncutGems"
    };

    public static readonly string[] VerifiedUniqueTypes =
    {
        "UniqueWeapons",
        "UniqueArmours",
        "UniqueAccessories",
        "UniqueFlasks",
        "UniqueJewels",
        "UniqueCharms",
        "UniqueTablets"
    };

    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;

    public PoeNinjaClient(HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsClient = false;
        }
        else
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            _httpClient = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(15)
            };
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Poe2MultiPricer/0.1 (read-only economy snapshot)");
            _ownsClient = true;
        }
    }

    public async Task<PriceSnapshot> FetchLeagueSnapshotAsync(string league, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(league))
            throw new ArgumentException("League must not be empty.", nameof(league));

        var snapshot = new PriceSnapshot
        {
            League = league,
            FetchedAtUtc = DateTimeOffset.UtcNow,
            PrimaryUnit = "divine",
            SourceNote = "poe.ninja PoE 2 exchange + stash unique overviews (read-only)"
        };

        var encodedLeague = Uri.EscapeDataString(league);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var type in VerifiedExchangeTypes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = new Uri($"https://{ApprovedHost}/poe2/api/economy/exchange/current/overview?league={encodedLeague}&type={Uri.EscapeDataString(type)}");
            EnsureApprovedUri(uri);

            using var response = await _httpClient.GetAsync(uri, cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                throw new InvalidOperationException($"Refusing redirect ({(int)response.StatusCode}) from {uri}.");
            }
            if (!response.IsSuccessStatusCode)
            {
                continue;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            ParseExchangeOverview(doc.RootElement, type, snapshot, seen);
        }

        foreach (var type in VerifiedUniqueTypes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = new Uri($"https://{ApprovedHost}/poe2/api/economy/stash/current/item/overview?league={encodedLeague}&type={Uri.EscapeDataString(type)}");
            EnsureApprovedUri(uri);

            using var response = await _httpClient.GetAsync(uri, cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                throw new InvalidOperationException($"Refusing redirect ({(int)response.StatusCode}) from {uri}.");
            }
            if (!response.IsSuccessStatusCode)
            {
                continue;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            ParseStashItemOverview(doc.RootElement, snapshot);
        }

        return snapshot;
    }

    /// <summary>
    /// Parses a poe.ninja PoE 2 stash/current/item/overview response for uniques.
    /// Intentionally ignores `icon` / `image` URLs at runtime.
    /// Skips corrupted listings and marks duplicate uncorrupted (name, baseType) entries
    /// as variant-specific so PriceMatcher never guesses a variant roll price.
    /// </summary>
    public static void ParseStashItemOverview(JsonElement root, PriceSnapshot snapshot)
    {
        var primaryUnit = snapshot.PrimaryUnit;
        if (root.TryGetProperty("core", out var core))
        {
            if (core.TryGetProperty("primary", out var p) && p.ValueKind == JsonValueKind.String)
            {
                primaryUnit = p.GetString() ?? "divine";
                if (snapshot.RatesFromPrimary.Count == 0)
                    snapshot.PrimaryUnit = primaryUnit;
            }
            if (core.TryGetProperty("rates", out var rates) && rates.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in rates.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDouble(out var rate) && rate > 0)
                        snapshot.RatesFromPrimary[prop.Name] = rate;
                }
                snapshot.RatesFromPrimary[primaryUnit] = 1.0;
            }
        }

        if (!root.TryGetProperty("lines", out var linesArr) || linesArr.ValueKind != JsonValueKind.Array)
            return;

        var parsed = new List<PriceEntry>();
        var nameBaseCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var lineEl in linesArr.EnumerateArray())
        {
            // Skip corrupted listings so we only represent generic uncorrupted uniques.
            if (lineEl.TryGetProperty("corrupted", out var corrEl) && corrEl.ValueKind == JsonValueKind.True)
                continue;

            var name = lineEl.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(name)) continue;

            var baseType = lineEl.TryGetProperty("baseType", out var btEl) ? btEl.GetString() : null;
            var detailsId = lineEl.TryGetProperty("detailsId", out var dEl) ? dEl.GetString() : null;
            var numericId = lineEl.TryGetProperty("id", out var idEl)
                ? (idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt64().ToString() : idEl.GetString())
                : null;
            var entryId = !string.IsNullOrWhiteSpace(detailsId) ? detailsId : (numericId ?? name);

            double? primaryValue = null;
            if (lineEl.TryGetProperty("primaryValue", out var pvEl) && pvEl.ValueKind == JsonValueKind.Number && pvEl.TryGetDouble(out var pv))
                primaryValue = pv;

            var countKey = $"{name.Trim().ToLowerInvariant()}|{(baseType ?? string.Empty).Trim().ToLowerInvariant()}";
            nameBaseCounts[countKey] = nameBaseCounts.GetValueOrDefault(countKey, 0) + 1;

            parsed.Add(new PriceEntry
            {
                Id = entryId,
                Name = name,
                BaseType = baseType,
                Category = "Unique",
                DetailsId = detailsId,
                PrimaryValue = primaryValue,
                PrimaryUnit = primaryUnit,
                IsVariantSpecific = false
            });
        }

        foreach (var entry in parsed)
        {
            var countKey = $"{entry.Name.Trim().ToLowerInvariant()}|{(entry.BaseType ?? string.Empty).Trim().ToLowerInvariant()}";
            if (nameBaseCounts.GetValueOrDefault(countKey, 0) > 1)
                entry.IsVariantSpecific = true;
            snapshot.Entries.Add(entry);
        }
    }

    public static void ParseExchangeOverview(
        JsonElement root,
        string fallbackCategory,
        PriceSnapshot snapshot,
        HashSet<string>? seen = null)
    {
        var primaryUnit = "divine";
        if (root.TryGetProperty("core", out var core))
        {
            if (core.TryGetProperty("primary", out var p) && p.ValueKind == JsonValueKind.String)
            {
                primaryUnit = p.GetString() ?? "divine";
                if (snapshot.RatesFromPrimary.Count == 0)
                    snapshot.PrimaryUnit = primaryUnit;
            }

            if (core.TryGetProperty("rates", out var rates) && rates.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in rates.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDouble(out var rate) && rate > 0)
                    {
                        snapshot.RatesFromPrimary[prop.Name] = rate;
                    }
                }
                snapshot.RatesFromPrimary[primaryUnit] = 1.0;
            }
        }

        // Build id -> (name, category, detailsId) lookup from `items` array.
        // Intentionally IGNORE `image` field!
        var itemsMeta = new Dictionary<string, (string Name, string Category, string? DetailsId)>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("items", out var itemsArr) && itemsArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var itemEl in itemsArr.EnumerateArray())
            {
                var id = itemEl.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(id)) continue;
                var name = itemEl.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? id : id;
                var cat = itemEl.TryGetProperty("category", out var cEl) ? cEl.GetString() ?? fallbackCategory : fallbackCategory;
                var detailsId = itemEl.TryGetProperty("detailsId", out var dEl) ? dEl.GetString() : null;
                itemsMeta[id] = (name, cat, detailsId);
            }
        }

        if (!root.TryGetProperty("lines", out var linesArr) || linesArr.ValueKind != JsonValueKind.Array)
            return;

        foreach (var lineEl in linesArr.EnumerateArray())
        {
            var id = lineEl.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(id)) continue;

            itemsMeta.TryGetValue(id, out var meta);
            var cat = string.IsNullOrWhiteSpace(meta.Category) ? fallbackCategory : meta.Category;
            var key = $"{cat}::{id}";
            if (seen is not null && !seen.Add(key))
                continue;

            double? primaryValue = null;
            if (lineEl.TryGetProperty("primaryValue", out var pvEl) && pvEl.ValueKind == JsonValueKind.Number && pvEl.TryGetDouble(out var pv))
                primaryValue = pv;

            double? vol = null;
            if (lineEl.TryGetProperty("volumePrimaryValue", out var vEl) && vEl.ValueKind == JsonValueKind.Number && vEl.TryGetDouble(out var v))
                vol = v;

            snapshot.Entries.Add(new PriceEntry
            {
                Id = id,
                Name = string.IsNullOrWhiteSpace(meta.Name) ? id : meta.Name,
                Category = cat,
                DetailsId = meta.DetailsId,
                PrimaryValue = primaryValue,
                PrimaryUnit = primaryUnit,
                IsVariantSpecific = false,
                VolumePrimaryValue = vol
            });
        }
    }

    public static void EnsureApprovedUri(Uri uri)
    {
        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Refusing non-HTTPS pricing URL: {uri}");
        if (!string.Equals(uri.Host, ApprovedHost, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Refusing unapproved pricing host '{uri.Host}'. Only '{ApprovedHost}' is allowed.");
    }

    public void Dispose()
    {
        if (_ownsClient)
            _httpClient.Dispose();
    }
}
