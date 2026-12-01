from __future__ import annotations

import json
from pathlib import Path
import unittest
from ffxi_texture_lab.extract_dat import TextureBlockInfo
from ffxi_texture_lab.policy_routing import (
    effective_policy_sha256,
    load_policy_set,
    route_texture,
    summarize_policy_routes,
)


def texture(name: str, *, flag: int = 0xA1, texture_format: str = "DXT1") -> TextureBlockInfo:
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
        payload_offset=77,
        payload_size=8,
    )


class TexturePolicyRoutingTests(unittest.TestCase):
    def test_profile_set_is_versioned_and_creative_processing_is_disabled(self) -> None:
        policy_set = load_policy_set()

        self.assertEqual(policy_set.id, "ffxi-empirical-all-textures")
        self.assertEqual(policy_set.version, 3)
        self.assertEqual(len(policy_set.sha256), 64)
        self.assertFalse(any(profile.creative_enabled for profile in policy_set.profiles.values()))

    def test_effective_policy_identity_matches_shared_cross_language_vector(self) -> None:
        fixture_path = Path(__file__).parent / "fixtures" / "policy_identity_default.json"
        vector = json.loads(fixture_path.read_text(encoding="utf-8"))
        policy_set = load_policy_set()

        self.assertEqual(policy_set.sha256, vector["policy_file_sha256"])
        self.assertEqual(effective_policy_sha256(policy_set, vector["selection_policy"]),
                         vector["effective_policy_sha256"])

    def test_proven_model_dxt_routes_to_faithful_restoration(self) -> None:
        route = route_texture(texture("model wall"), load_policy_set())

        self.assertEqual(route.category, "eligible")
        self.assertEqual(route.asset_class, "zone-material")
        self.assertEqual(route.policy_id, "faithful-zone-material")
        self.assertEqual(route.policy_label, "Broad empirical restoration")
        self.assertEqual(route.policy_action, "enhance")
        self.assertFalse(route.creative_enabled)

    def test_recognized_indexed_model_stays_original_as_unsupported(self) -> None:
        route = route_texture(
            texture("model icon", flag=0x01, texture_format="INDEX8"),
            load_policy_set(),
        )

        self.assertEqual(route.category, "unsupported-processing")
        self.assertEqual(route.asset_class, "zone-material")
        self.assertEqual(route.policy_action, "unsupported")

    def test_reviewed_native_layout_is_kept_original_without_becoming_codec_debt(self) -> None:
        route = route_texture(
            texture("model special", flag=0xB1, texture_format="BGR32"),
            load_policy_set(),
        )

        self.assertEqual(route.category, "ignored-original")
        self.assertEqual(route.asset_class, "unclassified")
        self.assertEqual(route.policy_action, "keep-original")
        self.assertEqual(route.classification_source, "reviewed-native-layout-contract")

    def test_semantic_classes_remain_descriptive_without_blocking_enhancement(self) -> None:
        policy_set = load_policy_set()
        effect = route_texture(texture("effect glow"), policy_set)
        map_texture = route_texture(texture("ex2_data map"), policy_set)
        unknown = route_texture(texture("tim knif_bs0"), policy_set)

        self.assertEqual(effect.asset_class, "effects-particles")
        self.assertEqual(map_texture.asset_class, "interface-map")
        self.assertEqual(unknown.asset_class, "unclassified")
        self.assertTrue(all(route.policy_action == "enhance" for route in (effect, map_texture, unknown)))
        self.assertEqual(unknown.classification_confidence, "contract")

    def test_source_payload_does_not_override_normal_enhancement_route(self) -> None:
        route = route_texture(
            texture("effect glow"),
            load_policy_set(),
            source_data=bytes(96),
        )

        self.assertEqual(route.category, "eligible")
        self.assertEqual(route.policy_id, "faithful-zone-material")
        self.assertEqual(route.policy_action, "enhance")

    def test_summary_counts_actions_classes_and_profiles(self) -> None:
        policy_set = load_policy_set()
        routes = [
            route_texture(texture("model wall"), policy_set),
            route_texture(texture("effect glow"), policy_set),
            route_texture(texture("mystery value"), policy_set),
        ]

        summary = summarize_policy_routes(routes, policy_set)

        self.assertEqual(summary["action_counts"], {"enhance": 3})
        self.assertEqual(summary["asset_class_counts"]["zone-material"], 1)
        self.assertEqual(summary["asset_class_counts"]["unclassified"], 1)
        self.assertFalse(summary["creative_enabled"])


if __name__ == "__main__":
    unittest.main()
