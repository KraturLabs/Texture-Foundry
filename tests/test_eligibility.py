from __future__ import annotations

import unittest

from ffxi_texture_lab.eligibility import cleaner_eligibility, codec_capability, treatment_lane
from ffxi_texture_lab.extract_dat import TextureBlockInfo


def texture(
    name: str,
    *,
    flag: int = 0xA1,
    texture_format: str = "DXT3",
) -> TextureBlockInfo:
    return TextureBlockInfo(
        block_index=0,
        block_offset=0,
        block_size=96,
        block_name="tex",
        texture_name=name,
        flag=flag,
        texture_format=texture_format,
        width=4,
        height=4,
        payload_offset=85,
        payload_size=8,
    )


class CleanerEligibilityTests(unittest.TestCase):
    def test_all_a1_dxt_names_are_eligible(self) -> None:
        for name in (
            "model   s_stone",
            "effect glow",
            "tim hf_body",
            "data mystery",
            "",
        ):
            with self.subTest(name=name):
                category, reason = cleaner_eligibility(texture(name))
                self.assertEqual(category, "eligible")
                self.assertIn("semantic protection is disabled", reason)

    def test_unreviewed_formats_are_codec_limited_regardless_of_name(self) -> None:
        for name in ("model s_stone", "menu acre", "tim hf_body", ""):
            with self.subTest(name=name):
                category, reason = cleaner_eligibility(
                    texture(name, flag=0x01, texture_format="INDEX8_PAL32")
                )
                self.assertEqual(category, "unsupported-processing")
                self.assertIn("dimension-changing", reason)

    def test_reviewed_native_layouts_are_intentionally_original(self) -> None:
        candidates = (
            texture("m_dup ji", flag=0xB1, texture_format="INDEX4"),
            texture("altana fans", flag=0xB1, texture_format="BGR32"),
            texture("shiplt lt", flag=0x91, texture_format="INDEX8_PAL32"),
        )
        for candidate in candidates:
            with self.subTest(texture_format=candidate.texture_format):
                self.assertEqual(codec_capability(candidate)[0], "intentionally-original")
                category, reason = cleaner_eligibility(candidate)
                self.assertEqual(category, "ignored-original")
                self.assertIn("excluded from enhancement counts", reason)

    def test_dimension_changing_indexed_codecs_are_enabled(self) -> None:
        candidates = (
            texture("model wall", flag=0xB1, texture_format="INDEX8"),
            texture("effect glow", flag=0x81, texture_format="INDEX8_DXT3"),
        )
        for candidate in candidates:
            with self.subTest(texture_format=candidate.texture_format):
                self.assertEqual(codec_capability(candidate)[0], "enhancement-ready")
                category, reason = cleaner_eligibility(candidate)
                self.assertEqual(category, "eligible")
                self.assertIn("enhanceable", reason)

    def test_empty_placeholder_has_no_enhancement_payload(self) -> None:
        category, reason = cleaner_eligibility(
            texture("unnamed", flag=0xA1, texture_format="EMPTY_A1")
        )
        self.assertEqual(category, "ignored-original")
        self.assertIn("no pixels", reason)

    def test_treatment_lanes_follow_codec_capability(self) -> None:
        cases = {
            ("model wall", "zone-scenery"): "restorable-now",
            ("model wall", "zone-scenery", 0xB1, "INDEX8"): "restorable-now",
            ("menu acre", "unknown"): "restorable-now",
            ("smk cloud", "unknown"): "restorable-now",
            ("tim hf_body", "character-model"): "restorable-now",
            ("menu acre", "ui", 0x01, "INDEX8_PAL32"): "indexed-enhancement",
            ("shiplt lt", "effect", 0x91, "INDEX8_PAL32"): "unsupported-native-originals",
        }
        for values, expected in cases.items():
            name, category, *format_values = values
            candidate = texture(
                name,
                flag=format_values[0] if format_values else 0xA1,
                texture_format=format_values[1] if format_values else "DXT3",
            )
            with self.subTest(name=name, category=category):
                self.assertEqual(treatment_lane(candidate, category), expected)


if __name__ == "__main__":
    unittest.main()
