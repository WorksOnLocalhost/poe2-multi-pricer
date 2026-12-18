#!/usr/bin/env python3
"""
One-time official Path of Exile 2 catalog bootstrap script.

MANUAL USE ONLY:
  The runtime overlay, its build, hotkey scans, and price refreshes must NEVER
  invoke this script automatically.

Verified sources used:
  - https://www.pathofexile.com/api/trade2/data/static
      Official trade static data: item IDs, display names, categories, and
      relative icon paths under /gen/image/...
  - https://www.pathofexile.com/api/trade2/data/items
      Official trade item data: unique item names, base types, and categories.
  - https://poe.ninja/poe2/api/economy/stash/current/item/overview (opt-in via default;
      skip with --skip-unique-icons)
      Metadata lookup ONLY for unique items to obtain their official web.poecdn.com
      icon URLs and grid footprints (decoded from GGG's base64 /gen/image/... token).
      NOTE: Only web.poecdn.com image URLs are accepted; no third-party image hosts.
  - https://web.poecdn.com/gen/image/...
      Official GGG CDN serving the icon PNGs.

Usage:
  python tools/fetch_catalog.py --output data/catalog
  python tools/fetch_catalog.py --output data/catalog --refresh
  python tools/fetch_catalog.py --output data/catalog --skip-uniques
  python tools/fetch_catalog.py --output data/catalog --skip-unique-icons
  python tools/fetch_catalog.py --output data/catalog --all-icons
"""

from __future__ import annotations

import argparse
import base64
import hashlib
import json
import re
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass, field
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Dict, List, Optional, Set, Tuple

CATALOG_SCHEMA_VERSION = 1

ALLOWED_HOSTS: Set[str] = {
    "www.pathofexile.com",
    "web.poecdn.com",
    "poe.ninja",
}

IMAGE_ALLOWED_HOSTS: Set[str] = {
    "web.poecdn.com",
}

STATIC_DATA_URL = "https://www.pathofexile.com/api/trade2/data/static"
ITEMS_DATA_URL = "https://www.pathofexile.com/api/trade2/data/items"
POENINJA_INDEX_URL = "https://poe.ninja/poe2/api/data/index-state"
POENINJA_STASH_OVERVIEW_URL = "https://poe.ninja/poe2/api/economy/stash/current/item/overview"
CDN_BASE_URL = "https://web.poecdn.com"

POENINJA_UNIQUE_TYPES: List[str] = [
    "UniqueWeapons",
    "UniqueArmours",
    "UniqueAccessories",
    "UniqueFlasks",
    "UniqueJewels",
    "UniqueCharms",
    "UniqueTablets",
]

USER_AGENT = "poe2-multi-pricer-catalog-bootstrap/0.1 (manual one-time official catalog fetcher)"

DEFAULT_ICON_CATEGORIES: Set[str] = {
    "Currency",
    "Ritual",
    "Fragments",
    "Expedition",
    "Verisium",
}

NAME_ONLY_STATIC_CATEGORIES: Set[str] = {
    "Runes",
    "Essences",
    "Delirium",
    "Breach",
    "Abyss",
    "Forgemarks",
    "UncutGems",
    "Waystones",
}

MAX_JSON_BYTES = 10 * 1024 * 1024  # 10 MB
MAX_IMAGE_BYTES = 2 * 1024 * 1024  # 2 MB
MAX_REDIRECTS = 3
DEFAULT_DELAY_SECONDS = 0.15
DEFAULT_RETRIES = 3
DEFAULT_TIMEOUT_SECONDS = 20

# Safe filename slug regex
_SLUG_RE = re.compile(r"[^a-z0-9._-]+")


class SecurityError(RuntimeError):
    """Raised when a URL or redirect violates the HTTPS/host allowlist policy."""


class _NoRedirectHandler(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        # We handle redirects manually so every hop is validated against ALLOWED_HOSTS.
        return None


@dataclass
class BootstrapStats:
    fetched_icons: int = 0
    reused_icons: int = 0
    skipped_icons: int = 0
    missing_icons: int = 0
    metadata_entries: int = 0
    unique_entries: int = 0
    gaps: List[str] = field(default_factory=list)


def validate_url(url: str, allowed_hosts: Set[str] = ALLOWED_HOSTS) -> urllib.parse.ParseResult:
    parsed = urllib.parse.urlparse(url)
    if parsed.scheme.lower() != "https":
        raise SecurityError(f"Refusing non-HTTPS URL: {url}")
    host = (parsed.hostname or "").lower()
    if host not in allowed_hosts:
        raise SecurityError(f"Refusing host outside official allowlist ({host}): {url}")
    return parsed


def build_opener() -> urllib.request.OpenerDirector:
    return urllib.request.build_opener(_NoRedirectHandler())


def http_get_bytes(
    url: str,
    max_bytes: int,
    allowed_hosts: Set[str] = ALLOWED_HOSTS,
    timeout: int = DEFAULT_TIMEOUT_SECONDS,
    retries: int = DEFAULT_RETRIES,
    extra_headers: Optional[Dict[str, str]] = None,
) -> Tuple[bytes, Dict[str, str], str]:
    """
    Perform an HTTPS GET strictly restricted to allowed_hosts.
    Rejects redirects to hosts outside allowed_hosts.
    Returns (body_bytes, response_headers_lower, final_url).
    """
    opener = build_opener()
    current_url = url
    redirects = 0

    while True:
        validate_url(current_url, allowed_hosts)
        headers = {"User-Agent": USER_AGENT}
        if extra_headers:
            headers.update(extra_headers)
        req = urllib.request.Request(current_url, headers=headers, method="GET")

        last_err: Optional[Exception] = None
        for attempt in range(retries):
            try:
                with opener.open(req, timeout=timeout) as resp:
                    status = getattr(resp, "status", 200)
                    if status in (301, 302, 303, 307, 308):
                        location = resp.headers.get("Location")
                        if not location:
                            raise RuntimeError(f"Redirect {status} without Location from {current_url}")
                        redirects += 1
                        if redirects > MAX_REDIRECTS:
                            raise RuntimeError(f"Too many redirects fetching {url}")
                        current_url = urllib.parse.urljoin(current_url, location)
                        validate_url(current_url, allowed_hosts)
                        break
                    data = _read_bounded(resp, max_bytes, current_url)
                    resp_headers = {k.lower(): v for k, v in resp.headers.items()}
                    return data, resp_headers, current_url
            except urllib.error.HTTPError as e:
                if e.code in (301, 302, 303, 307, 308):
                    location = e.headers.get("Location")
                    if not location:
                        raise RuntimeError(f"Redirect {e.code} without Location from {current_url}") from e
                    redirects += 1
                    if redirects > MAX_REDIRECTS:
                        raise RuntimeError(f"Too many redirects fetching {url}") from e
                    current_url = urllib.parse.urljoin(current_url, location)
                    validate_url(current_url, allowed_hosts)
                    last_err = None
                    break
                if e.code in (429, 500, 502, 503, 504) and attempt + 1 < retries:
                    wait = min(2.0 ** attempt, 8.0)
                    retry_after = e.headers.get("Retry-After")
                    if retry_after:
                        try:
                            wait = max(wait, min(float(retry_after), 15.0))
                        except ValueError:
                            pass
                    time.sleep(wait)
                    last_err = e
                    continue
                raise
            except (urllib.error.URLError, TimeoutError) as e:
                if attempt + 1 < retries:
                    time.sleep(min(2.0 ** attempt, 8.0))
                    last_err = e
                    continue
                raise
        else:
            if last_err is not None:
                raise last_err


def _read_bounded(resp: Any, max_bytes: int, url: str) -> bytes:
    content_length = resp.headers.get("Content-Length") if hasattr(resp, "headers") else None
    if content_length:
        try:
            if int(content_length) > max_bytes:
                raise ValueError(f"Response too large ({content_length} > {max_bytes}) from {url}")
        except ValueError as e:
            if "Response too large" in str(e):
                raise
    chunks: List[bytes] = []
    total = 0
    while True:
        chunk = resp.read(65536)
        if not chunk:
            break
        total += len(chunk)
        if total > max_bytes:
            raise ValueError(f"Response exceeded size limit ({max_bytes} bytes) from {url}")
        chunks.append(chunk)
    return b"".join(chunks)


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for block in iter(lambda: f.read(65536), b""):
            h.update(block)
    return h.hexdigest()


def slugify(value: str) -> str:
    s = value.strip().lower().replace(" ", "-")
    s = _SLUG_RE.sub("-", s).strip("-.")
    return s or "item"


def normalize_name(name: str) -> str:
    return re.sub(r"\s+", " ", name.strip().lower())


def image_filename_for(category: str, item_id: str, image_url: str) -> str:
    url_hash = hashlib.sha256(image_url.encode("utf-8")).hexdigest()[:12]
    parsed = urllib.parse.urlparse(image_url)
    ext = Path(parsed.path).suffix.lower()
    if ext not in (".png", ".webp", ".jpg", ".jpeg"):
        ext = ".png"
    return f"{slugify(category)}_{slugify(item_id)}_{url_hash}{ext}"


def resolve_image_url(raw_image: str, cdn_base: str = CDN_BASE_URL) -> str:
    if raw_image.startswith("/"):
        return cdn_base.rstrip("/") + raw_image
    return raw_image


def decode_grid_footprint_from_icon_url(image_url: str) -> Tuple[Optional[int], Optional[int]]:
    """
    Decode GGG's base64 metadata token inside /gen/image/<b64>/... URLs to extract
    (gridWidth, gridHeight) when present. Returns (None, None) if unavailable.
    """
    if "/gen/image/" not in image_url:
        return None, None
    try:
        token = image_url.split("/gen/image/", 1)[1].split("/", 1)[0]
        padded = token + "=" * (-len(token) % 4)
        payload = json.loads(base64.b64decode(padded).decode("utf-8"))
        if isinstance(payload, list) and len(payload) >= 3 and isinstance(payload[2], dict):
            meta = payload[2]
            w = meta.get("w")
            h = meta.get("h")
            if isinstance(w, int) and w > 0 and isinstance(h, int) and h > 0:
                return w, h
    except Exception:
        pass
    return None, None


def extract_unique_icon_index(
    poeninja_unique_overviews: List[Dict[str, Any]],
) -> Dict[Tuple[str, str], Dict[str, Any]]:
    """
    Build a lookup from (normalized_name, normalized_base_type) ->
      {"imageUrl": ..., "gridWidth": ..., "gridHeight": ..., "poeNinjaId": ...}
    and also fallback by normalized_name when unambiguous.
    Only accepts HTTPS URLs hosted on IMAGE_ALLOWED_HOSTS (web.poecdn.com).
    """
    index: Dict[Tuple[str, str], Dict[str, Any]] = {}
    for overview in poeninja_unique_overviews:
        for line in overview.get("lines", []):
            if line.get("corrupted"):
                continue
            name = (line.get("name") or "").strip()
            base_type = (line.get("baseType") or "").strip()
            icon = (line.get("icon") or "").strip()
            if not name or not icon:
                continue
            try:
                validate_url(icon, IMAGE_ALLOWED_HOSTS)
            except SecurityError:
                continue
            gw, gh = decode_grid_footprint_from_icon_url(icon)
            rec = {
                "imageUrl": icon,
                "gridWidth": gw,
                "gridHeight": gh,
                "poeNinjaId": line.get("id"),
                "detailsId": line.get("detailsId"),
            }
            key = (normalize_name(name), normalize_name(base_type))
            index.setdefault(key, rec)
            # Also store name-only fallback only if not already set (or same icon)
            name_key = (normalize_name(name), "")
            if name_key not in index:
                index[name_key] = rec
    return index


def load_existing_catalog(catalog_path: Path) -> Tuple[Dict[str, Dict[str, Any]], Dict[str, Dict[str, Any]]]:
    """
    Returns (existing_items_by_key, existing_images_by_source_url).
    """
    items_by_key: Dict[str, Dict[str, Any]] = {}
    images_by_url: Dict[str, Dict[str, Any]] = {}
    if not catalog_path.is_file():
        return items_by_key, images_by_url
    try:
        data = json.loads(catalog_path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return items_by_key, images_by_url

    for item in data.get("items", []):
        key = f"{item.get('category','')}::{item.get('id','')}"
        items_by_key[key] = item
        src_url = item.get("source", {}).get("imageUrl")
        local_rel = item.get("localImagePath")
        sha = item.get("imageSha256")
        if src_url and local_rel and sha:
            images_by_url[src_url] = {
                "localImagePath": local_rel,
                "imageSha256": sha,
            }
    return items_by_key, images_by_url


def build_catalog(
    output_dir: Path,
    static_data: Dict[str, Any],
    items_data: Optional[Dict[str, Any]],
    *,
    poeninja_unique_overviews: Optional[List[Dict[str, Any]]] = None,
    refresh: bool = False,
    all_icons: bool = False,
    include_uniques: bool = True,
    delay_seconds: float = DEFAULT_DELAY_SECONDS,
    fetch_image_fn=None,
) -> Tuple[Dict[str, Any], BootstrapStats]:
    """
    Build the local catalog JSON and download/reuse icons under output_dir/images/.
    `fetch_image_fn(url) -> bytes` may be injected for offline tests.
    """
    output_dir.mkdir(parents=True, exist_ok=True)
    images_dir = output_dir / "images"
    images_dir.mkdir(parents=True, exist_ok=True)

    catalog_path = output_dir / "items.json"
    existing_items, existing_images_by_url = load_existing_catalog(catalog_path)
    stats = BootstrapStats()

    icon_categories = set(DEFAULT_ICON_CATEGORIES)
    if all_icons:
        icon_categories |= NAME_ONLY_STATIC_CATEGORIES

    # Map canonical image URL -> (local_rel_path, sha256)
    downloaded_url_cache: Dict[str, Tuple[str, str]] = {}
    catalog_items: List[Dict[str, Any]] = []

    if fetch_image_fn is None:
        def _default_fetch(url: str) -> bytes:
            validate_url(url, IMAGE_ALLOWED_HOSTS)
            body, _, _ = http_get_bytes(url, max_bytes=MAX_IMAGE_BYTES, allowed_hosts=IMAGE_ALLOWED_HOSTS)
            return body
        fetch_image_fn = _default_fetch

    def _acquire_icon(cat_id: str, item_id: str, image_url: str) -> Tuple[Optional[str], Optional[str]]:
        if image_url in downloaded_url_cache:
            stats.reused_icons += 1
            return downloaded_url_cache[image_url]

        prev = existing_images_by_url.get(image_url)
        if prev and not refresh:
            candidate_file = output_dir / prev["localImagePath"]
            if candidate_file.is_file():
                actual_sha = sha256_file(candidate_file)
                if actual_sha == prev["imageSha256"]:
                    downloaded_url_cache[image_url] = (prev["localImagePath"], actual_sha)
                    stats.reused_icons += 1
                    return prev["localImagePath"], actual_sha

        try:
            if delay_seconds > 0 and stats.fetched_icons > 0:
                time.sleep(delay_seconds)
            img_bytes = fetch_image_fn(image_url)
            new_sha = sha256_bytes(img_bytes)
            fname = image_filename_for(cat_id, item_id, image_url)
            dest = images_dir / fname
            local_rel = f"images/{fname}"
            if dest.is_file() and sha256_file(dest) == new_sha:
                stats.reused_icons += 1
            else:
                dest.write_bytes(img_bytes)
                stats.fetched_icons += 1
            downloaded_url_cache[image_url] = (local_rel, new_sha)
            return local_rel, new_sha
        except Exception as exc:
            stats.missing_icons += 1
            stats.gaps.append(f"Icon download failed for {cat_id}/{item_id}: {exc}")
            return None, None

    for cat in static_data.get("result", []):
        cat_id = cat.get("id", "")
        if cat_id not in DEFAULT_ICON_CATEGORIES and cat_id not in NAME_ONLY_STATIC_CATEGORIES:
            continue

        want_icon = cat_id in icon_categories
        for entry in cat.get("entries", []):
            item_id = entry.get("id", "")
            text = (entry.get("text") or "").strip()
            if not item_id or not text or item_id == "sep":
                continue

            raw_image = entry.get("image")
            image_url = resolve_image_url(raw_image) if raw_image else None
            local_image_path: Optional[str] = None
            image_sha256: Optional[str] = None

            if want_icon and image_url:
                local_image_path, image_sha256 = _acquire_icon(cat_id, item_id, image_url)
            elif want_icon and not image_url:
                stats.missing_icons += 1
            else:
                stats.skipped_icons += 1

            # Preserve any locally maintained recognition metadata separated from source metadata.
            key = f"{cat_id}::{item_id}"
            prev_rec = existing_items.get(key, {}).get("recognition", {})
            item_record: Dict[str, Any] = {
                "id": item_id,
                "name": text,
                "normalizedName": normalize_name(text),
                "category": cat_id,
                "isUnique": False,
                "baseType": None,
                "gridWidth": None,
                "gridHeight": None,
                "localImagePath": local_image_path,
                "imageSha256": image_sha256,
                "source": {
                    "metadataEndpoint": STATIC_DATA_URL,
                    "sourceCategory": cat_id,
                    "imageUrl": image_url,
                },
                "recognition": {
                    "enabled": prev_rec.get("enabled", True),
                    "ambiguousGroup": prev_rec.get("ambiguousGroup"),
                    "notes": prev_rec.get("notes"),
                },
            }
            catalog_items.append(item_record)
            stats.metadata_entries += 1

    # Add unique item names from official trade2/data/items, enriched with web.poecdn.com
    # icon URLs and grid footprints from poe.ninja PoE 2 unique stash overview metadata (if provided).
    unique_icon_index = extract_unique_icon_index(poeninja_unique_overviews or [])
    unique_icons_matched = 0
    unique_icons_missing = 0

    if include_uniques and items_data is not None:
        unique_count = 0
        for cat in items_data.get("result", []):
            cat_id = cat.get("id", "")
            for entry in cat.get("entries", []):
                flags = entry.get("flags") or {}
                if not flags.get("unique"):
                    continue
                name = (entry.get("name") or "").strip()
                base_type = (entry.get("type") or "").strip() or None
                if not name:
                    continue
                base_slug = f"-{slugify(base_type)}" if base_type else ""
                item_id = f"unique-{slugify(cat_id)}-{slugify(name)}{base_slug}"
                key = f"Unique::{item_id}"
                prev_rec = existing_items.get(key, {}).get("recognition", {})

                norm_name = normalize_name(name)
                norm_base = normalize_name(base_type or "")
                icon_meta = unique_icon_index.get((norm_name, norm_base)) or unique_icon_index.get((norm_name, ""))

                image_url: Optional[str] = None
                local_image_path: Optional[str] = None
                image_sha256: Optional[str] = None
                grid_w: Optional[int] = None
                grid_h: Optional[int] = None
                icon_endpoint: Optional[str] = None

                if icon_meta is not None:
                    image_url = icon_meta["imageUrl"]
                    grid_w = icon_meta["gridWidth"]
                    grid_h = icon_meta["gridHeight"]
                    icon_endpoint = POENINJA_STASH_OVERVIEW_URL
                    local_image_path, image_sha256 = _acquire_icon("Unique", item_id, image_url)
                    if local_image_path:
                        unique_icons_matched += 1
                    else:
                        unique_icons_missing += 1
                else:
                    unique_icons_missing += 1

                default_enabled = local_image_path is not None
                catalog_items.append({
                    "id": item_id,
                    "name": name,
                    "normalizedName": norm_name,
                    "category": "Unique",
                    "isUnique": True,
                    "baseType": base_type,
                    "gridWidth": grid_w,
                    "gridHeight": grid_h,
                    "localImagePath": local_image_path,
                    "imageSha256": image_sha256,
                    "source": {
                        "metadataEndpoint": ITEMS_DATA_URL,
                        "iconMetadataEndpoint": icon_endpoint,
                        "sourceCategory": cat_id,
                        "imageUrl": image_url,
                    },
                    "recognition": {
                        "enabled": prev_rec.get("enabled", default_enabled),
                        "ambiguousGroup": prev_rec.get("ambiguousGroup"),
                        "notes": prev_rec.get(
                            "notes",
                            None if default_enabled else "No matching web.poecdn.com icon found in poe.ninja unique overview.",
                        ),
                    },
                })
                unique_count += 1
        stats.unique_entries = unique_count
        if unique_icons_missing > 0:
            stats.gaps.append(
                f"Unique items ({unique_icons_matched}/{unique_count} matched with icons): "
                f"{unique_icons_missing} entries had no matching web.poecdn.com icon in the poe.ninja unique overview."
            )

    stats.gaps.append(
        "Grid footprints (gridWidth/gridHeight): trade2/data/static does not expose inventory cell dimensions; "
        "unique footprints are decoded from GGG's /gen/image/<base64>/... icon tokens."
    )
    stats.gaps.append(
        "Expedition Runeshape Rewards: no dedicated official GGG Runeshape reward list endpoint was verified; "
        "OCR matches against official static and unique item names."
    )

    catalog: Dict[str, Any] = {
        "schemaVersion": CATALOG_SCHEMA_VERSION,
        "generatedAtUtc": datetime.now(timezone.utc).isoformat(),
        "sources": {
            "staticMetadata": STATIC_DATA_URL,
            "itemsMetadata": ITEMS_DATA_URL if (include_uniques and items_data is not None) else None,
            "uniqueIconMetadata": POENINJA_STASH_OVERVIEW_URL if poeninja_unique_overviews else None,
            "imageCdnHost": CDN_BASE_URL,
            "allowedHosts": sorted(ALLOWED_HOSTS),
        },
        "redistributionNotice": (
            "Downloaded artwork belongs to Grinding Gear Games. Do NOT commit or redistribute "
            "data/catalog/images/ in public releases without verifying GGG's asset redistribution terms."
        ),
        "gaps": stats.gaps,
        "items": catalog_items,
    }

    catalog_path.write_text(json.dumps(catalog, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    return catalog, stats


def parse_args(argv: Optional[List[str]] = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Manually fetch the official Path of Exile 2 item catalog and icons."
    )
    parser.add_argument(
        "--output",
        type=Path,
        default=Path("data/catalog"),
        help="Output directory for items.json and images/ (default: data/catalog).",
    )
    parser.add_argument(
        "--refresh",
        action="store_true",
        help="Re-check existing icons against the official CDN instead of trusting cached SHA-256.",
    )
    parser.add_argument(
        "--all-icons",
        action="store_true",
        help="Also download icons for Runes, Essences, Delirium, Breach, Abyss, Forgemarks, UncutGems, Waystones.",
    )
    parser.add_argument(
        "--skip-uniques",
        action="store_true",
        help="Skip fetching unique item names from trade2/data/items.",
    )
    parser.add_argument(
        "--skip-unique-icons",
        action="store_true",
        help="Skip fetching unique item icon URLs and footprints via poe.ninja metadata.",
    )
    parser.add_argument(
        "--league",
        type=str,
        default=None,
        help="League name for poe.ninja unique icon metadata lookup (default: first indexed league from index-state).",
    )
    parser.add_argument(
        "--delay",
        type=float,
        default=DEFAULT_DELAY_SECONDS,
        help=f"Delay in seconds between icon downloads (default: {DEFAULT_DELAY_SECONDS}).",
    )
    return parser.parse_args(argv)


def _detect_active_poeninja_league() -> str:
    idx_bytes, _, _ = http_get_bytes(POENINJA_INDEX_URL, max_bytes=MAX_JSON_BYTES)
    idx_data = json.loads(idx_bytes.decode("utf-8"))
    for l in idx_data.get("economyLeagues", []):
        if l.get("indexed") and l.get("name"):
            return str(l["name"])
    for l in idx_data.get("economyLeagues", []):
        if l.get("name"):
            return str(l["name"])
    return "Standard"


def _fetch_poeninja_unique_overviews(league: str) -> List[Dict[str, Any]]:
    encoded_league = urllib.parse.quote(league)
    overviews: List[Dict[str, Any]] = []
    for u_type in POENINJA_UNIQUE_TYPES:
        url = f"{POENINJA_STASH_OVERVIEW_URL}?league={encoded_league}&type={urllib.parse.quote(u_type)}"
        print(f"[fetch_catalog] Fetching unique metadata ({u_type}) from poe.ninja ({league}) ...")
        try:
            body, _, _ = http_get_bytes(url, max_bytes=MAX_JSON_BYTES)
            overviews.append(json.loads(body.decode("utf-8")))
        except Exception as exc:
            print(f"[fetch_catalog] Warning: failed to fetch {u_type}: {exc}")
    return overviews


def main(argv: Optional[List[str]] = None) -> int:
    args = parse_args(argv)
    print(f"[fetch_catalog] Output directory: {args.output}")
    print(f"[fetch_catalog] Allowed metadata hosts: {', '.join(sorted(ALLOWED_HOSTS))}")
    print(f"[fetch_catalog] Allowed image hosts: {', '.join(sorted(IMAGE_ALLOWED_HOSTS))}")
    print(f"[fetch_catalog] Fetching {STATIC_DATA_URL} ...")

    static_bytes, _, _ = http_get_bytes(STATIC_DATA_URL, max_bytes=MAX_JSON_BYTES)
    static_data = json.loads(static_bytes.decode("utf-8"))

    items_data: Optional[Dict[str, Any]] = None
    poeninja_uniques: List[Dict[str, Any]] = []
    if not args.skip_uniques:
        print(f"[fetch_catalog] Fetching {ITEMS_DATA_URL} ...")
        items_bytes, _, _ = http_get_bytes(ITEMS_DATA_URL, max_bytes=MAX_JSON_BYTES)
        items_data = json.loads(items_bytes.decode("utf-8"))
        if not args.skip_unique_icons:
            league = args.league or _detect_active_poeninja_league()
            poeninja_uniques = _fetch_poeninja_unique_overviews(league)

    _, stats = build_catalog(
        args.output,
        static_data,
        items_data,
        poeninja_unique_overviews=poeninja_uniques,
        refresh=args.refresh,
        all_icons=args.all_icons,
        include_uniques=not args.skip_uniques,
        delay_seconds=max(0.0, args.delay),
    )

    print("\n=== Catalog Bootstrap Summary ===")
    print(f"  Static entries : {stats.metadata_entries}")
    print(f"  Unique entries : {stats.unique_entries}")
    print(f"  Icons fetched  : {stats.fetched_icons}")
    print(f"  Icons reused   : {stats.reused_icons}")
    print(f"  Icons skipped  : {stats.skipped_icons}")
    print(f"  Icons missing  : {stats.missing_icons}")
    if stats.gaps:
        print("\n=== Reported Gaps ===")
        for gap in stats.gaps:
            print(f"  - {gap}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
