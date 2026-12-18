# PoE 2 Multi-Pricer

> [!WARNING]
> **AI-Generated Project Notice:** This entire project — including all source code, tests, scripts, workflow files, and documentation — was written by AI. Review the code and use it at your own discretion.

A fully external Windows desktop overlay (C# / .NET 8 / WPF) that batch-prices visible rewards in **Path of Exile 2** for:

1. **Ritual Favours** grid (local template matching with multi-cell footprint grouping)
2. **Expedition Runeshape Combinations** list (local `Windows.Media.Ocr` matching against the local catalog)

> **Disclaimer:** This tool is an independent, unofficial external overlay. It is **not** approved by Grinding Gear Games and makes **no** claim of being ban-proof.

---

## Architecture & Strict Boundaries

- **Fully external:** Never opens game process handles, reads/writes memory, injects code, hooks graphics APIs, installs drivers, inspects packets, reads game files/logs, monitors the clipboard, or simulates input.
- **Single-shot hotkeys (`RegisterHotKey`):** Uses `MOD_NOREPEAT` so holding a key does not trigger repeated scans. No low-level keyboard hooks. Overlapping scans are prevented.
- **Single-shot capture:** Each scan hotkey press performs one GDI `BitBlt` capture of the configured screen rectangle strictly into memory. No continuous capture, background polling, or scanning on scroll/hover/reroll.
- **Transparent, click-through overlay:** Uses `WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW`. Hides the previous overlay before capturing so badges cannot contaminate recognition.
- **Rescan manually:** Players **must** press the scan hotkey again after scrolling, rerolling, or moving either panel.
- **Dismiss & auto-hide:** Pressing the dismiss hotkey or hitting the auto-hide timeout hides the overlay and **never** triggers a capture.
- **Memory-only pixels:** The live app never saves or uploads screenshots, crops, recognized items, or diagnostics. No telemetry, login, cookies, admin privileges, installer, or auto-updater.

---

## Network Traffic Separation

### 1. One-Time Manual Catalog Bootstrap (`tools/fetch_catalog.py`)
The runtime app, its build, hotkey scans, and price refreshes **never** invoke this script. Run it manually to populate `data/catalog/`:

```powershell
python tools/fetch_catalog.py --output data/catalog
```

Options:
- `--refresh` — Re-check existing icons against the official CDN instead of trusting cached SHA-256.
- `--all-icons` — Also download icons for Runes, Essences, Delirium, Breach, Abyss, Forgemarks, UncutGems, and Waystones.
- `--skip-uniques` — Skip unique item names from `trade2/data/items`.
- `--skip-unique-icons` — Skip fetching unique icon URLs and grid footprints via `poe.ninja` metadata.
- `--league "<League>"` — Override league name for `poe.ninja` unique metadata lookup.
- `--delay 0.15` — Delay between icon downloads (seconds).

**Hosts contacted by manual bootstrap only:**
- `https://www.pathofexile.com/api/trade2/data/static` (names, IDs, categories, relative icon paths)
- `https://www.pathofexile.com/api/trade2/data/items` (unique item names & base types)
- `https://poe.ninja/poe2/api/data/index-state` and `https://poe.ninja/poe2/api/economy/stash/current/item/overview` (metadata lookup for unique item `web.poecdn.com` icon URLs and base64-encoded `(gridWidth, gridHeight)` footprints)
- `https://web.poecdn.com` (`/gen/image/...` PNG icons — the **only** allowed image host)

All redirects outside this allowlist are rejected. Each distinct icon URL is downloaded **once** and verified by SHA-256 on reruns.

**Redistribution notice:** Downloaded artwork belongs to Grinding Gear Games. Keep `data/catalog/images/` out of public repositories and releases unless redistribution is permitted under GGG's terms.

**Known catalog gaps (reported in `data/catalog/items.json`):**
- `trade2/data/static` does **not** expose inventory cell dimensions; unique footprints (`gridWidth`/`gridHeight`) are decoded from GGG's `/gen/image/<base64>/...` icon tokens.
- Some static currency tiers (`Chaos/Greater/Perfect Chaos`, `Exalted`, `Regal`, `Augmentation`, `Transmutation`, and `Thaumaturgic Flux Lv 8–20`) share identical PNG files in `trade2/data/static` and are intentionally left unpriced rather than guessed.
- No dedicated official GGG Runeshape reward list endpoint was verified; Expedition OCR matches against the official static and unique item names.

### 2. Runtime Overlay Traffic
The running overlay makes **read-only HTTPS GET** requests **only** to `poe.ninja`:
- `https://poe.ninja/poe2/api/economy/exchange/current/overview?league={league}&type={type}`
  - Verified types: `Currency`, `Fragments`, `Ritual`, `Expedition`, `Runes`, `Essences`, `Delirium`, `Breach`, `Abyss`, `Verisium`, `Forgemarks`, `UncutGems`.
- `https://poe.ninja/poe2/api/economy/stash/current/item/overview?league={league}&type={type}`
  - Verified plural unique types: `UniqueWeapons`, `UniqueArmours`, `UniqueAccessories`, `UniqueFlasks`, `UniqueJewels`, `UniqueCharms`, `UniqueTablets`.
  - Corrupted entries are skipped; duplicate uncorrupted `(name, baseType)` entries are marked variant-specific and left unpriced.
- `image` and `icon` URLs in `poe.ninja` responses are **ignored at runtime**. Redirects to hosts outside `poe.ninja` are rejected.
- No per-item requests, no official trade site requests, no artwork requests at runtime.
- Prices are cached per league with a configurable refresh interval (`priceRefreshMinutes`). Hotkey scans reuse the cached snapshot — they do **not** download images or prices per scan. Refreshing prices never triggers a screen capture.

To verify outbound requests on Windows, run the app with Windows Resource Monitor, Wireshark, or a local proxy filtered on `Poe2MultiPricer.exe` — you should see requests only to `poe.ninja:443` when refreshing prices, and zero requests during hotkey scans when the snapshot is cached.

---

## Build, Test, and Run

If you do not have the .NET 8 SDK installed globally, install it locally without admin rights using Microsoft's script:

```powershell
# Or use system dotnet if already installed
$dotnet = "$env:LOCALAPPDATA\dotnet-sdk\dotnet.exe"

& $dotnet build Poe2MultiPricer.sln -c Release
& $dotnet test Poe2MultiPricer.sln -c Release
```

Run the Python catalog bootstrap unit tests:

```powershell
python -m unittest discover -s tools -p "test_*.py" -v
```

Run the desktop overlay:

```powershell
& $dotnet run --project src\Poe2MultiPricer.App\Poe2MultiPricer.App.csproj -c Release
```

---

## Calibration & Usage

1. Run `python tools/fetch_catalog.py --output data/catalog` once (or point **Catalog directory** to your generated folder).
2. Launch Path of Exile 2 in **Windowed** or **Borderless Windowed** mode.
3. Open **Ritual Favours** in-game, then click **Pick Region** in the settings window and drag over the Ritual Favours grid.
4. Repeat for **Expedition Runeshape** (drag over the visible reward-name rows).
5. Configure **League**, **Price display unit** (`Auto`, `Divine`, `Chaos`, `Exalted`), **Scan hotkey** (default `Ctrl+F8`), and **Dismiss hotkey** (default `Ctrl+F9`).
6. Click **Save & Apply Hotkeys**.
7. Press `Ctrl+F8` to scan once; press `Ctrl+F9` to dismiss. Rescan after scrolling, rerolling, or moving the panel.

### Multi-Monitor & DPI Limitations
- The app declares `PerMonitorV2` DPI awareness and maps physical capture pixels to WPF DIPs using the monitor's DPI scale and the capture region origin.
- For the MVP, keep each calibrated capture region on a **single monitor** so one uniform DPI scale applies. Regions spanning monitors with different DPI scales may show badge offsets.

---

## Offline Preview Mode (No Game, No Network)

```powershell
.\src\Poe2MultiPricer.App\bin\Release\net8.0-windows10.0.19041.0\Poe2MultiPricer.exe `
  --preview `
  --image path\to\screenshot.png `
  --catalog data\catalog `
  --prices fixtures\prices\sample_snapshot.json `
  --out preview_annotated.png `
  --panel ritual
```

The live app never writes screenshots to disk as a side effect of `--preview` existing.

---

## Acceptance Checks Status

| Check | Status | Notes |
| --- | --- | --- |
| 1. Single scan / no repeat | Unit + Win32 `MOD_NOREPEAT` | Needs live game verification for hold-key behavior |
| 2. Dismiss / expiry / scroll / refresh = no capture | Verified by design | Separate handlers; no scroll/timer capture hooks |
| 3. Wrong screen = no badges | Unit tested | `RitualRecognizer_WrongScreenProducesNoBadges` |
| 4. Multi-cell Ritual item = 1 badge | Unit tested | `RitualRecognizer_MultiCellItemGetsOneBadge_AndMatchesWithStackCornerOverlay` |
| 5. Ambiguous / missing / variant-unique = no fake values | Unit tested | `RitualRecognizer_SuppressesAmbiguousIdenticalIcons`, `PriceMatcher_DistinguishesMissingFromZero_AndRejectsVariantSpecificUniques` |
| 6. Expedition rows & clipped skip | Unit tested | `ExpeditionRecognizer_SkipsClippedRowsAndHandlesTotalsOnlyWhenConfident` |
| 7. DPI mapping & click-through overlay | Unit tested (`CoordinateMapper`) + Win32 ex-styles | Needs live Windows 100%/125%/150%/200% game verification |
| 8. Local icon loading & offline preview | Unit tested | `OfflinePreviewRenderer_ProducesAnnotatedImageWithoutNetworking` |
| 9. Empty-dir catalog generation & rerun reuse | Unit tested | `tools/test_fetch_catalog.py` |
