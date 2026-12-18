#!/usr/bin/env python3
"""Offline unit tests for tools/fetch_catalog.py."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import fetch_catalog  # noqa: E402


SAMPLE_STATIC = {
    "result": [
        {
            "id": "Ritual",
            "label": "Ritual",
            "entries": [
                {
                    "id": "omen-of-chance",
                    "text": "Omen of Chance",
                    "image": "/gen/image/sample/OmenOfChance.png",
                },
                {
                    "id": "omen-duplicate-icon",
                    "text": "Omen Duplicate Icon",
                    "image": "/gen/image/sample/OmenOfChance.png",
                },
            ],
        },
        {
            "id": "Currency",
            "label": "Currency",
            "entries": [
                {
                    "id": "divine",
                    "text": "Divine Orb",
                    "image": "/gen/image/sample/DivineOrb.png",
                },
            ],
        },
        {
            "id": "Runes",
            "label": "Runes",
            "entries": [
                {
                    "id": "adept-rune",
                    "text": "Adept Rune",
                    "image": "/gen/image/sample/AdeptRune.png",
                },
            ],
        },
    ]
}

SAMPLE_ITEMS = {
    "result": [
        {
            "id": "accessory",
            "label": "Accessories",
            "entries": [
                {
                    "type": "Gold Ring",
                    "name": "Andvarius",
                    "text": "Andvarius Gold Ring",
                    "flags": {"unique": True},
                },
                {
                    "type": "Iron Ring",
                    "text": "Iron Ring",
                },
            ],
        }
    ]
}


class FetchCatalogTests(unittest.TestCase):
    def test_validate_url_enforces_https_and_allowlist(self) -> None:
        fetch_catalog.validate_url("https://www.pathofexile.com/api/trade2/data/static")
        fetch_catalog.validate_url("https://web.poecdn.com/gen/image/abc/test.png")

        with self.assertRaises(fetch_catalog.SecurityError):
            fetch_catalog.validate_url("http://www.pathofexile.com/api/trade2/data/static")
        with self.assertRaises(fetch_catalog.SecurityError):
            fetch_catalog.validate_url("https://evil.example.com/icon.png")
        # Metadata allowlist allows poe.ninja, while image host allowlist restricts strictly to web.poecdn.com
        fetch_catalog.validate_url("https://poe.ninja/poe2/api/data/index-state", fetch_catalog.ALLOWED_HOSTS)
        with self.assertRaises(fetch_catalog.SecurityError):
            fetch_catalog.validate_url("https://poe.ninja/some-icon.png", fetch_catalog.IMAGE_ALLOWED_HOSTS)

    def test_unique_icon_enrichment_decodes_grid_footprint_and_reuses(self) -> None:
        import base64

        token_2x1 = base64.b64encode(
            json.dumps([25, 14, {"f": "2DItems/Rings/Unique", "w": 2, "h": 1, "scale": 1, "realm": "poe2"}]).encode("utf-8")
        ).decode("ascii")
        valid_icon = f"https://web.poecdn.com/gen/image/{token_2x1}/abc123/Andvarius.png"

        unique_overviews = [
            {
                "lines": [
                    {
                        "id": 101,
                        "name": "Andvarius",
                        "baseType": "Gold Ring",
                        "icon": valid_icon,
                        "corrupted": False,
                    },
                    {
                        "id": 102,
                        "name": "Evil Unique",
                        "baseType": "Gold Ring",
                        "icon": "https://evil.example.com/icon.png",
                        "corrupted": False,
                    },
                ]
            }
        ]

        gw, gh = fetch_catalog.decode_grid_footprint_from_icon_url(valid_icon)
        self.assertEqual((gw, gh), (2, 1))

        calls = []

        def fake_fetch(url: str) -> bytes:
            calls.append(url)
            if url == valid_icon:
                return b"\x89PNG\r\n\x1a\nANDVARIUS"
            return b"\x89PNG\r\n\x1a\nGENERIC"

        with tempfile.TemporaryDirectory() as tmp:
            out_dir = Path(tmp) / "catalog"
            cat, stats = fetch_catalog.build_catalog(
                out_dir,
                SAMPLE_STATIC,
                SAMPLE_ITEMS,
                poeninja_unique_overviews=unique_overviews,
                delay_seconds=0.0,
                fetch_image_fn=fake_fetch,
            )
            andv = next(i for i in cat["items"] if i["name"] == "Andvarius")
            self.assertEqual((andv["gridWidth"], andv["gridHeight"]), (2, 1))
            self.assertTrue(andv["recognition"]["enabled"])
            self.assertIsNotNone(andv["localImagePath"])
            self.assertEqual(stats.fetched_icons, 3)

            # Second run must reuse unique icon without refetching
            calls.clear()
            _, stats2 = fetch_catalog.build_catalog(
                out_dir,
                SAMPLE_STATIC,
                SAMPLE_ITEMS,
                poeninja_unique_overviews=unique_overviews,
                delay_seconds=0.0,
                fetch_image_fn=fake_fetch,
            )
            self.assertEqual(stats2.fetched_icons, 0)
            self.assertEqual(len(calls), 0)

    def test_empty_dir_generation_and_reuse_on_rerun(self) -> None:
        fake_images = {
            "https://web.poecdn.com/gen/image/sample/OmenOfChance.png": b"\x89PNG\r\n\x1a\nOMEN",
            "https://web.poecdn.com/gen/image/sample/DivineOrb.png": b"\x89PNG\r\n\x1a\nDIVINE",
        }
        calls = []

        def fake_fetch(url: str) -> bytes:
            calls.append(url)
            return fake_images[url]

        with tempfile.TemporaryDirectory() as tmp:
            out_dir = Path(tmp) / "catalog"

            # First run from empty directory
            cat1, stats1 = fetch_catalog.build_catalog(
                out_dir,
                SAMPLE_STATIC,
                SAMPLE_ITEMS,
                delay_seconds=0.0,
                fetch_image_fn=fake_fetch,
            )
            self.assertEqual(stats1.fetched_icons, 2)
            # Duplicate icon URL reused within same run
            self.assertEqual(stats1.reused_icons, 1)
            # Rune skipped by default (name-only)
            self.assertEqual(stats1.skipped_icons, 1)
            self.assertEqual(stats1.metadata_entries, 4)
            self.assertEqual(stats1.unique_entries, 1)
            self.assertEqual(len(calls), 2)
            self.assertTrue((out_dir / "items.json").is_file())
            self.assertTrue(len(cat1["gaps"]) >= 2)

            # Verify JSON schema and SHA-256 presence
            loaded = json.loads((out_dir / "items.json").read_text(encoding="utf-8"))
            self.assertEqual(loaded["schemaVersion"], 1)
            divine = next(i for i in loaded["items"] if i["id"] == "divine")
            self.assertEqual(divine["imageSha256"], fetch_catalog.sha256_bytes(fake_images["https://web.poecdn.com/gen/image/sample/DivineOrb.png"]))
            self.assertTrue((out_dir / divine["localImagePath"]).is_file())
            self.assertIn("source", divine)
            self.assertIn("recognition", divine)

            # Second run must reuse valid local files without refetching
            calls.clear()
            _, stats2 = fetch_catalog.build_catalog(
                out_dir,
                SAMPLE_STATIC,
                SAMPLE_ITEMS,
                delay_seconds=0.0,
                fetch_image_fn=fake_fetch,
            )
            self.assertEqual(stats2.fetched_icons, 0)
            self.assertEqual(stats2.reused_icons, 3)
            self.assertEqual(len(calls), 0)

            # Refresh detects changed bytes
            fake_images["https://web.poecdn.com/gen/image/sample/DivineOrb.png"] = b"\x89PNG\r\n\x1a\nDIVINE_V2"
            calls.clear()
            _, stats3 = fetch_catalog.build_catalog(
                out_dir,
                SAMPLE_STATIC,
                SAMPLE_ITEMS,
                refresh=True,
                delay_seconds=0.0,
                fetch_image_fn=fake_fetch,
            )
            self.assertEqual(stats3.fetched_icons, 1)
            self.assertEqual(stats3.reused_icons, 2)
            self.assertEqual(len(calls), 2)


if __name__ == "__main__":
    unittest.main()
