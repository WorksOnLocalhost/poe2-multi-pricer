using System.Text.Json.Serialization;

namespace Poe2MultiPricer.Core.Models;

public sealed class ItemCatalog
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; }

    [JsonPropertyName("generatedAtUtc")]
    public string? GeneratedAtUtc { get; set; }

    [JsonPropertyName("sources")]
    public CatalogSources? Sources { get; set; }

    [JsonPropertyName("redistributionNotice")]
    public string? RedistributionNotice { get; set; }

    [JsonPropertyName("gaps")]
    public List<string> Gaps { get; set; } = new();

    [JsonPropertyName("items")]
    public List<CatalogItem> Items { get; set; } = new();
}

public sealed class CatalogSources
{
    [JsonPropertyName("staticMetadata")]
    public string? StaticMetadata { get; set; }

    [JsonPropertyName("itemsMetadata")]
    public string? ItemsMetadata { get; set; }

    [JsonPropertyName("imageCdnHost")]
    public string? ImageCdnHost { get; set; }

    [JsonPropertyName("allowedHosts")]
    public List<string> AllowedHosts { get; set; } = new();
}

public sealed class CatalogItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("normalizedName")]
    public string NormalizedName { get; set; } = string.Empty;

    [JsonPropertyName("category")]
    public string Category { get; set; } = string.Empty;

    [JsonPropertyName("isUnique")]
    public bool IsUnique { get; set; }

    [JsonPropertyName("baseType")]
    public string? BaseType { get; set; }

    [JsonPropertyName("gridWidth")]
    public int? GridWidth { get; set; }

    [JsonPropertyName("gridHeight")]
    public int? GridHeight { get; set; }

    [JsonPropertyName("localImagePath")]
    public string? LocalImagePath { get; set; }

    [JsonPropertyName("imageSha256")]
    public string? ImageSha256 { get; set; }

    [JsonPropertyName("source")]
    public SourceMetadata? Source { get; set; }

    [JsonPropertyName("recognition")]
    public RecognitionMetadata? Recognition { get; set; }
}

public sealed class SourceMetadata
{
    [JsonPropertyName("metadataEndpoint")]
    public string? MetadataEndpoint { get; set; }

    [JsonPropertyName("sourceCategory")]
    public string? SourceCategory { get; set; }

    [JsonPropertyName("imageUrl")]
    public string? ImageUrl { get; set; }
}

public sealed class RecognitionMetadata
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("ambiguousGroup")]
    public string? AmbiguousGroup { get; set; }

    [JsonPropertyName("notes")]
    public string? Notes { get; set; }
}
