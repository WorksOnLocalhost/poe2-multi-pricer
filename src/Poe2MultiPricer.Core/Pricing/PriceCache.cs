using Poe2MultiPricer.Core.Models;

namespace Poe2MultiPricer.Core.Pricing;

/// <summary>
/// League-level in-memory snapshot cache with configurable refresh interval.
/// Refreshing prices NEVER triggers screen capture.
/// </summary>
public sealed class PriceCache
{
    private readonly IPoeNinjaClient? _client;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, PriceSnapshot> _snapshots = new(StringComparer.OrdinalIgnoreCase);

    public PriceCache(IPoeNinjaClient? client = null)
    {
        _client = client;
    }

    public void SetSnapshot(PriceSnapshot snapshot)
    {
        _snapshots[snapshot.League] = snapshot;
    }

    public PriceSnapshot? GetCached(string league)
    {
        return _snapshots.TryGetValue(league, out var snap) ? snap : null;
    }

    public async Task<PriceSnapshot?> GetOrRefreshAsync(
        string league,
        TimeSpan refreshInterval,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (_client is null)
            return GetCached(league);

        var existing = GetCached(league);
        if (!forceRefresh && existing is not null && !existing.IsStale(refreshInterval, DateTimeOffset.UtcNow))
            return existing;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            existing = GetCached(league);
            if (!forceRefresh && existing is not null && !existing.IsStale(refreshInterval, DateTimeOffset.UtcNow))
                return existing;

            var fetched = await _client.FetchLeagueSnapshotAsync(league, cancellationToken).ConfigureAwait(false);
            _snapshots[league] = fetched;
            return fetched;
        }
        finally
        {
            _gate.Release();
        }
    }
}
