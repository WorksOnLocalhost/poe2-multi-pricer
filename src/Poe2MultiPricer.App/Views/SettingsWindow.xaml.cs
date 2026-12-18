using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Poe2MultiPricer.App.Native;
using Poe2MultiPricer.App.Ocr;
using Poe2MultiPricer.App.Services;
using Poe2MultiPricer.Core.Catalog;
using Poe2MultiPricer.Core.Models;
using Poe2MultiPricer.Core.Pricing;
using Poe2MultiPricer.Core.Recognition;
using Poe2MultiPricer.Core.Scan;

namespace Poe2MultiPricer.App.Views;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private readonly HotkeyManager _hotkeys = new();
    private readonly BadgeOverlayWindow _overlay = new();
    private readonly PoeNinjaClient _ninjaClient = new();
    private readonly PriceCache _priceCache;
    private readonly WindowsOcrEngine _ocrEngine = new();
    private readonly ScanController _scanController;

    private LoadedCatalog? _catalog;

    public SettingsWindow()
    {
        InitializeComponent();
        _settings = SettingsStore.Load();
        _priceCache = new PriceCache(_ninjaClient);
        _scanController = new ScanController(
            new RitualRecognizer(),
            new ExpeditionRecognizer(_ocrEngine));

        PopulateFieldsFromSettings();
        TryLoadCatalog();

        _hotkeys.ScanHotkeyPressed += async (_, _) => await HandleScanHotkeyAsync();
        _hotkeys.DismissHotkeyPressed += (_, _) => Dispatcher.Invoke(() =>
        {
            _overlay.HideOverlay();
            LastScanStatusText.Text = "Overlay dismissed (no capture triggered).";
        });

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            _hotkeys.Attach(hwnd);
            RegisterHotkeys();
        };

        Closed += (_, _) =>
        {
            _hotkeys.Dispose();
            _overlay.Close();
            _ninjaClient.Dispose();
        };
    }

    private void PopulateFieldsFromSettings()
    {
        LeagueBox.Text = _settings.League;
        UnitCombo.SelectedIndex = (int)_settings.PriceDisplayUnit;
        AutoHideBox.Text = _settings.AutoHideSeconds.ToString();
        RefreshMinutesBox.Text = _settings.PriceRefreshMinutes.ToString();
        RowTotalsCheck.IsChecked = _settings.ShowExpeditionRowTotals;
        ScanHotkeyBox.Text = _settings.ScanHotkey.DisplayText;
        DismissHotkeyBox.Text = _settings.DismissHotkey.DisplayText;
        CatalogDirBox.Text = _settings.CatalogDirectory;
        LivePricingCheck.IsChecked = _settings.LivePricingEnabled;
        UpdateRegionLabels();
    }

    private void UpdateRegionLabels()
    {
        RitualRegionText.Text = FormatRegion(_settings.RitualRegion);
        ExpeditionRegionText.Text = FormatRegion(_settings.ExpeditionRegion);
    }

    private static string FormatRegion(PixelRect? r) =>
        r is null ? "Not calibrated" : $"({r.X}, {r.Y})  {r.Width}×{r.Height} px";

    private bool ApplyFieldsToSettings(out string? error)
    {
        error = null;
        _settings.League = LeagueBox.Text.Trim();
        _settings.PriceDisplayUnit = (PriceDisplayUnit)Math.Clamp(UnitCombo.SelectedIndex, 0, 3);
        if (!int.TryParse(AutoHideBox.Text, out var autoHide) || autoHide < 0 || autoHide > 300)
        {
            error = "Auto-hide timeout must be 0–300 seconds.";
            return false;
        }
        _settings.AutoHideSeconds = autoHide;

        if (!int.TryParse(RefreshMinutesBox.Text, out var refreshMin) || refreshMin < 1 || refreshMin > 240)
        {
            error = "Price refresh interval must be 1–240 minutes.";
            return false;
        }
        _settings.PriceRefreshMinutes = refreshMin;

        _settings.ShowExpeditionRowTotals = RowTotalsCheck.IsChecked == true;
        _settings.CatalogDirectory = CatalogDirBox.Text.Trim();
        _settings.LivePricingEnabled = LivePricingCheck.IsChecked == true;

        if (!TryParseHotkey(ScanHotkeyBox.Text, out var scanHk))
        {
            error = $"Could not parse scan hotkey '{ScanHotkeyBox.Text}'. Example: Ctrl+F8";
            return false;
        }
        if (!TryParseHotkey(DismissHotkeyBox.Text, out var dismissHk))
        {
            error = $"Could not parse dismiss hotkey '{DismissHotkeyBox.Text}'. Example: Ctrl+F9";
            return false;
        }
        _settings.ScanHotkey = scanHk;
        _settings.DismissHotkey = dismissHk;
        return true;
    }

    private void RegisterHotkeys()
    {
        var (ok1, err1) = _hotkeys.Register(HotkeyManager.ScanHotkeyId, _settings.ScanHotkey);
        var (ok2, err2) = _hotkeys.Register(HotkeyManager.DismissHotkeyId, _settings.DismissHotkey);

        if (!ok1 || !ok2)
        {
            LastScanStatusText.Text = string.Join(" | ", new[] { err1, err2 }.Where(s => !string.IsNullOrEmpty(s)));
        }
        else
        {
            LastScanStatusText.Text = $"Hotkeys registered: Scan={_settings.ScanHotkey.DisplayText}, Dismiss={_settings.DismissHotkey.DisplayText}.";
        }
    }

    private void TryLoadCatalog()
    {
        try
        {
            var dir = ResolveCatalogPath(_settings.CatalogDirectory);
            _catalog = CatalogLoader.LoadFromDirectory(dir);
            var ocrNote = _ocrEngine.IsAvailable ? "Windows OCR ready" : "Windows OCR unavailable";
            CatalogStatusText.Text =
                $"Catalog: {_catalog.Catalog.Items.Count} entries ({_catalog.TemplateItems.Count} icon templates, {_catalog.MissingIconCount} missing icons). {ocrNote}.";
        }
        catch (Exception ex)
        {
            _catalog = null;
            CatalogStatusText.Text = $"Catalog missing/unreadable: {ex.Message}";
        }
    }

    private static string ResolveCatalogPath(string configured)
    {
        if (Path.IsPathRooted(configured)) return configured;
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, configured));
    }

    private async Task HandleScanHotkeyAsync()
    {
        if (_scanController.IsScanning)
            return;

        if (_catalog is null)
        {
            LastScanStatusText.Text = "Catalog not loaded. Run 'python tools/fetch_catalog.py --output data/catalog' manually first.";
            return;
        }

        // Hide previous overlay and wait briefly for DWM composition to clear it
        // so previous badges cannot contaminate the new single-shot capture.
        _overlay.HideOverlay();
        _overlay.UpdateLayout();
        await Task.Delay(120);

        PixelRect? targetRegion = _settings.RitualRegion ?? _settings.ExpeditionRegion;
        if (targetRegion is null || !targetRegion.IsValid)
        {
            LastScanStatusText.Text = "No capture region calibrated yet. Click 'Pick Region' first.";
            return;
        }

        try
        {
            var captured = ScreenCapture.CaptureRegion(targetRegion);

            PriceSnapshot? snapshot = _priceCache.GetCached(_settings.League);
            if (_settings.LivePricingEnabled &&
                (snapshot is null || snapshot.IsStale(TimeSpan.FromMinutes(_settings.PriceRefreshMinutes), DateTimeOffset.UtcNow)))
            {
                try
                {
                    snapshot = await _priceCache.GetOrRefreshAsync(
                        _settings.League,
                        TimeSpan.FromMinutes(_settings.PriceRefreshMinutes));
                    UpdatePriceStatus(snapshot);
                }
                catch (Exception ex)
                {
                    PriceStatusText.Text = $"Pricing refresh failed (using cached if any): {ex.Message}";
                }
            }

            var hasBothRegions = _settings.RitualRegion is { IsValid: true } && _settings.ExpeditionRegion is { IsValid: true };
            var initialPanel = hasBothRegions
                ? PanelKind.RitualFavours
                : (_settings.RitualRegion is { IsValid: true } ? PanelKind.Unknown : PanelKind.ExpeditionRuneshape);

            // When both regions are calibrated, scan RitualRegion strictly for Ritual Favours
            // so Expedition OCR never accidentally matches a cropped subset inside RitualRegion.
            var result = await _scanController.RunSingleScanAsync(captured, _catalog, snapshot, _settings, initialPanel);
            if (result is null) return;

            if (result.DetectedPanel == PanelKind.Unknown &&
                hasBothRegions &&
                targetRegion == _settings.RitualRegion)
            {
                var expCaptured = ScreenCapture.CaptureRegion(_settings.ExpeditionRegion!);
                var expResult = await _scanController.RunSingleScanAsync(expCaptured, _catalog, snapshot, _settings, PanelKind.ExpeditionRuneshape);
                if (expResult is not null && expResult.DetectedPanel == PanelKind.ExpeditionRuneshape)
                {
                    result = expResult;
                    targetRegion = _settings.ExpeditionRegion!;
                }
            }

            _overlay.ShowBadges(result, targetRegion, _settings.AutoHideSeconds);
            LastScanStatusText.Text = result.StatusMessage;
        }
        catch (Exception ex)
        {
            LastScanStatusText.Text = $"Scan error: {ex.Message}";
        }
    }

    private void UpdatePriceStatus(PriceSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            PriceStatusText.Text = "Pricing: no snapshot loaded.";
            return;
        }
        PriceStatusText.Text = $"Pricing: {snapshot.League} — {snapshot.Entries.Count} entries, fetched {snapshot.FetchedAtUtc:HH:mm:ss} UTC ({snapshot.PrimaryUnit} base).";
    }

    private void PickRitualRegion_Click(object sender, RoutedEventArgs e)
    {
        _overlay.HideOverlay();
        var picker = new RegionPickerWindow("Ritual Favours");
        if (picker.ShowDialog() == true && picker.SelectedScreenPixels is not null)
        {
            _settings.RitualRegion = picker.SelectedScreenPixels;
            SettingsStore.Save(_settings);
            UpdateRegionLabels();
            LastScanStatusText.Text = "Ritual Favours region saved.";
        }
    }

    private void PickExpeditionRegion_Click(object sender, RoutedEventArgs e)
    {
        _overlay.HideOverlay();
        var picker = new RegionPickerWindow("Expedition Runeshape");
        if (picker.ShowDialog() == true && picker.SelectedScreenPixels is not null)
        {
            _settings.ExpeditionRegion = picker.SelectedScreenPixels;
            SettingsStore.Save(_settings);
            UpdateRegionLabels();
            LastScanStatusText.Text = "Expedition Runeshape region saved.";
        }
    }

    private void ReloadCatalog_Click(object sender, RoutedEventArgs e)
    {
        _settings.CatalogDirectory = CatalogDirBox.Text.Trim();
        TryLoadCatalog();
    }

    private async void RefreshPrices_Click(object sender, RoutedEventArgs e)
    {
        if (!ApplyFieldsToSettings(out var err))
        {
            LastScanStatusText.Text = err!;
            return;
        }
        if (!_settings.LivePricingEnabled)
        {
            PriceStatusText.Text = "Live pricing is disabled in settings.";
            return;
        }
        PriceStatusText.Text = $"Refreshing {_settings.League} snapshot from poe.ninja...";
        try
        {
            var snap = await _priceCache.GetOrRefreshAsync(
                _settings.League,
                TimeSpan.FromMinutes(_settings.PriceRefreshMinutes),
                forceRefresh: true);
            UpdatePriceStatus(snap);
            LastScanStatusText.Text = "Price snapshot refreshed (no screen capture triggered).";
        }
        catch (Exception ex)
        {
            PriceStatusText.Text = $"Price refresh failed: {ex.Message}";
        }
    }

    private void SaveAndApply_Click(object sender, RoutedEventArgs e)
    {
        if (!ApplyFieldsToSettings(out var err))
        {
            LastScanStatusText.Text = err!;
            return;
        }
        SettingsStore.Save(_settings);
        RegisterHotkeys();
    }

    private void HideOverlay_Click(object sender, RoutedEventArgs e)
    {
        _overlay.HideOverlay();
        LastScanStatusText.Text = "Overlay hidden (no capture triggered).";
    }

    private static bool TryParseHotkey(string text, out HotkeyConfig config)
    {
        config = new HotkeyConfig();
        if (string.IsNullOrWhiteSpace(text)) return false;

        uint mods = 0;
        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;

        for (var i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    mods |= 0x0002;
                    break;
                case "alt":
                    mods |= 0x0001;
                    break;
                case "shift":
                    mods |= 0x0004;
                    break;
                case "win":
                    mods |= 0x0008;
                    break;
                default:
                    return false;
            }
        }

        if (!Enum.TryParse<Key>(parts[^1], ignoreCase: true, out var wpfKey))
            return false;

        var vk = (uint)KeyInterop.VirtualKeyFromKey(wpfKey);
        if (vk == 0) return false;

        config = new HotkeyConfig
        {
            Modifiers = mods,
            VirtualKey = vk,
            DisplayText = text.Trim()
        };
        return true;
    }
}
