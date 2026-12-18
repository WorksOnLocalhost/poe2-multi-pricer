using System.Text.Json.Serialization;

namespace Poe2MultiPricer.Core.Models;

public sealed class HotkeyConfig
{
    /// <summary>Bitmask of Windows MOD_* flags (MOD_ALT=1, MOD_CONTROL=2, MOD_SHIFT=4, MOD_WIN=8).</summary>
    [JsonPropertyName("modifiers")]
    public uint Modifiers { get; set; }

    /// <summary>Windows virtual-key code (e.g. VK_F8 = 0x77, VK_F9 = 0x78).</summary>
    [JsonPropertyName("virtualKey")]
    public uint VirtualKey { get; set; }

    [JsonPropertyName("displayText")]
    public string DisplayText { get; set; } = string.Empty;
}

public sealed class AppSettings
{
    [JsonPropertyName("league")]
    public string League { get; set; } = "Conquerors of Wraeclast";

    [JsonPropertyName("priceDisplayUnit")]
    public PriceDisplayUnit PriceDisplayUnit { get; set; } = PriceDisplayUnit.Auto;

    [JsonPropertyName("showExpeditionRowTotals")]
    public bool ShowExpeditionRowTotals { get; set; } = false;

    [JsonPropertyName("autoHideSeconds")]
    public int AutoHideSeconds { get; set; } = 15;

    [JsonPropertyName("priceRefreshMinutes")]
    public int PriceRefreshMinutes { get; set; } = 15;

    [JsonPropertyName("catalogDirectory")]
    public string CatalogDirectory { get; set; } = "data/catalog";

    [JsonPropertyName("scanHotkey")]
    public HotkeyConfig ScanHotkey { get; set; } = new()
    {
        Modifiers = 0x0002, // MOD_CONTROL
        VirtualKey = 0x77,  // F8
        DisplayText = "Ctrl+F8"
    };

    [JsonPropertyName("dismissHotkey")]
    public HotkeyConfig DismissHotkey { get; set; } = new()
    {
        Modifiers = 0x0002, // MOD_CONTROL
        VirtualKey = 0x78,  // F9
        DisplayText = "Ctrl+F9"
    };

    [JsonPropertyName("ritualRegion")]
    public PixelRect? RitualRegion { get; set; }

    [JsonPropertyName("expeditionRegion")]
    public PixelRect? ExpeditionRegion { get; set; }

    /// <summary>
    /// Optional explicit ID mappings from catalog item id to poe.ninja item id.
    /// Kept separate from source metadata.
    /// </summary>
    [JsonPropertyName("explicitPriceIdMappings")]
    public Dictionary<string, string> ExplicitPriceIdMappings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("livePricingEnabled")]
    public bool LivePricingEnabled { get; set; } = true;
}
