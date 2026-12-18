using System.Text.Json;
using Poe2MultiPricer.Core.Models;

namespace Poe2MultiPricer.Core.Pricing;

/// <summary>
/// Loads offline price snapshot fixtures for tests and offline preview mode.
/// </summary>
public static class FixturePriceProvider
{
    public static PriceSnapshot LoadFromFile(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Price fixture not found at '{path}'.", path);

        var json = File.ReadAllText(path);
        var snapshot = JsonSerializer.Deserialize<PriceSnapshot>(json)
            ?? throw new InvalidDataException($"Failed to parse price fixture JSON at '{path}'.");
        return snapshot;
    }
}
