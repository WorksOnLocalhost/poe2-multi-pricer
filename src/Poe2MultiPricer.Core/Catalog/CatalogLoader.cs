using System.Text.Json;
using Poe2MultiPricer.Core.Imaging;
using Poe2MultiPricer.Core.Models;

namespace Poe2MultiPricer.Core.Catalog;

public sealed class LoadedCatalog
{
    public ItemCatalog Catalog { get; }
    public string CatalogDirectory { get; }
    public IReadOnlyDictionary<string, RawImage> TemplatesByItemId { get; }
    public IReadOnlyList<CatalogItem> TemplateItems { get; }
    public IReadOnlyDictionary<string, List<CatalogItem>> ItemsByNormalizedName { get; }
    public int MissingIconCount { get; }

    public LoadedCatalog(
        ItemCatalog catalog,
        string catalogDirectory,
        Dictionary<string, RawImage> templatesByItemId,
        List<CatalogItem> templateItems,
        Dictionary<string, List<CatalogItem>> itemsByNormalizedName,
        int missingIconCount)
    {
        Catalog = catalog;
        CatalogDirectory = catalogDirectory;
        TemplatesByItemId = templatesByItemId;
        TemplateItems = templateItems;
        ItemsByNormalizedName = itemsByNormalizedName;
        MissingIconCount = missingIconCount;
    }
}

/// <summary>
/// Loads the local catalog JSON and local icon images from disk only.
/// Never performs network requests or invokes the bootstrap script.
/// </summary>
public static class CatalogLoader
{
    public static LoadedCatalog LoadFromDirectory(string catalogDirectory)
    {
        var itemsJsonPath = Path.Combine(catalogDirectory, "items.json");
        if (!File.Exists(itemsJsonPath))
        {
            throw new FileNotFoundException(
                $"Local catalog not found at '{itemsJsonPath}'. Run 'python tools/fetch_catalog.py --output data/catalog' manually to bootstrap it.",
                itemsJsonPath);
        }

        var json = File.ReadAllText(itemsJsonPath);
        var catalog = JsonSerializer.Deserialize<ItemCatalog>(json)
            ?? throw new InvalidDataException($"Failed to parse catalog JSON at '{itemsJsonPath}'.");

        var templates = new Dictionary<string, RawImage>(StringComparer.OrdinalIgnoreCase);
        var templateItems = new List<CatalogItem>();
        var byName = new Dictionary<string, List<CatalogItem>>(StringComparer.OrdinalIgnoreCase);
        var missingIcons = 0;

        foreach (var item in catalog.Items)
        {
            var norm = string.IsNullOrWhiteSpace(item.NormalizedName)
                ? NormalizeName(item.Name)
                : item.NormalizedName;
            item.NormalizedName = norm;

            if (!byName.TryGetValue(norm, out var list))
            {
                list = new List<CatalogItem>();
                byName[norm] = list;
            }
            list.Add(item);

            if (item.Recognition is { Enabled: false })
                continue;

            if (!string.IsNullOrWhiteSpace(item.LocalImagePath))
            {
                var fullPath = Path.Combine(catalogDirectory, item.LocalImagePath.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(fullPath))
                {
                    try
                    {
                        var img = RawImage.LoadPngFile(fullPath);
                        templates[item.Id] = img;
                        templateItems.Add(item);
                    }
                    catch
                    {
                        missingIcons++;
                    }
                }
                else
                {
                    missingIcons++;
                }
            }
        }

        return new LoadedCatalog(catalog, catalogDirectory, templates, templateItems, byName, missingIcons);
    }

    public static string NormalizeName(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var chars = value.Trim()
            .Replace('\u2019', '\'') // curly right apostrophe
            .Replace('\u2018', '\'') // curly left apostrophe
            .Replace('\u02BC', '\'') // modifier letter apostrophe
            .Replace('\u00B4', '\'') // acute accent
            .Replace('`', '\'')
            .ToLowerInvariant();
        var collapsed = string.Join(' ', chars.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        // Collapse OCR-inserted spaces around apostrophe possessives (e.g. "jeweller 's" -> "jeweller's")
        return collapsed.Replace(" 's", "'s").Replace("' s", "'s");
    }

    public static string StripApostrophes(string normalized) =>
        normalized.Replace("'", string.Empty);
}
