using Poe2MultiPricer.Core.Models;

namespace Poe2MultiPricer.Core.Pricing;

public interface IPoeNinjaClient
{
    Task<PriceSnapshot> FetchLeagueSnapshotAsync(string league, CancellationToken cancellationToken = default);
}
