using System.IO;
using System.Windows;
using Poe2MultiPricer.App.Ocr;
using Poe2MultiPricer.App.Views;
using Poe2MultiPricer.Core.Catalog;
using Poe2MultiPricer.Core.Imaging;
using Poe2MultiPricer.Core.Models;
using Poe2MultiPricer.Core.Preview;
using Poe2MultiPricer.Core.Pricing;

namespace Poe2MultiPricer.App;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Length > 0 && string.Equals(e.Args[0], "--preview", StringComparison.OrdinalIgnoreCase))
        {
            var exitCode = await RunOfflinePreviewCliAsync(e.Args);
            Shutdown(exitCode);
            return;
        }

        var settingsWindow = new SettingsWindow();
        MainWindow = settingsWindow;
        settingsWindow.Show();
    }

    private static async Task<int> RunOfflinePreviewCliAsync(string[] args)
    {
        try
        {
            string? imagePath = GetArg(args, "--image");
            string? catalogDir = GetArg(args, "--catalog");
            string? pricesPath = GetArg(args, "--prices");
            string? outPath = GetArg(args, "--out");
            string? panelStr = GetArg(args, "--panel");

            if (string.IsNullOrWhiteSpace(imagePath) ||
                string.IsNullOrWhiteSpace(catalogDir) ||
                string.IsNullOrWhiteSpace(pricesPath) ||
                string.IsNullOrWhiteSpace(outPath))
            {
                Console.Error.WriteLine(
                    "Usage: Poe2MultiPricer --preview --image <screenshot.png> --catalog <dir> --prices <snapshot.json> --out <annotated.png> [--panel ritual|expedition]");
                return 2;
            }

            var panel = panelStr?.ToLowerInvariant() switch
            {
                "ritual" => PanelKind.RitualFavours,
                "expedition" => PanelKind.ExpeditionRuneshape,
                _ => PanelKind.Unknown
            };

            var img = RawImage.LoadPngFile(imagePath);
            var catalog = CatalogLoader.LoadFromDirectory(catalogDir);
            var prices = FixturePriceProvider.LoadFromFile(pricesPath);
            var settings = new AppSettings { League = prices.League, LivePricingEnabled = false };

            var ocr = new WindowsOcrEngine();
            var (result, annotated) = await OfflinePreviewRenderer.RenderAsync(img, catalog, prices, settings, ocr, panel);
            annotated.SavePngFile(outPath);

            Console.WriteLine($"Panel: {result.DetectedPanel}");
            Console.WriteLine($"Status: {result.StatusMessage}");
            Console.WriteLine($"Badges: {result.Badges.Count}, Unpriced: {result.SkippedUnpricedCount}, Ambiguous: {result.SkippedAmbiguousCount}");
            Console.WriteLine($"Saved annotated preview to: {Path.GetFullPath(outPath)}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Offline preview failed: {ex.Message}");
            return 1;
        }
    }

    private static string? GetArg(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }
}
