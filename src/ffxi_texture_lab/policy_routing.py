from __future__ import annotations

import hashlib
import json
from collections import Counter
from dataclasses import dataclass
from pathlib import Path

from .eligibility import cleaner_eligibility
from .extract_dat import TextureBlockInfo


DEFAULT_PROFILE_SET_PATH = (
    Path(__file__).resolve().parents[2] / "config" / "texture_policy_profiles.json"
)
FAITHFUL_PROFILE_ID = "faithful-zone-material"
NATIVE_LAYOUT_PROFILE_ID = "native-layout-protected"
UNSUPPORTED_PROFILE_ID = "unsupported-processing"
ALLOWED_ACTIONS = {"enhance", "keep-original", "unsupported"}
DEFAULT_SELECTION_POLICY = "default"
OTHER_SELECTION_POLICY = "other"
SELECTION_POLICIES = {DEFAULT_SELECTION_POLICY, OTHER_SELECTION_POLICY}


def require_selection_policy(value: object) -> str:
    policy = str(value or DEFAULT_SELECTION_POLICY).strip().casefold()
    if policy not in SELECTION_POLICIES:
        raise ValueError(f"Unknown texture selection policy: {value!r}")
    return policy


def effective_policy_sha256(policy_set: "PolicySet", selection_policy: str) -> str:
    policy = require_selection_policy(selection_policy)
    return hashlib.sha256(f"{policy_set.sha256}\nselection-policy={policy}".encode("ascii")).hexdigest()


@dataclass(frozen=True)
class PolicyProfile:
    id: str
    version: int
    label: str
    action: str
    creative_enabled: bool
    asset_classes: tuple[str, ...]


@dataclass(frozen=True)
class PolicySet:
    id: str
    version: int
    sha256: str
    profiles: dict[str, PolicyProfile]


@dataclass(frozen=True)
class TexturePolicyRoute:
    category: str
    eligibility_reason: str
    asset_class: str
    classification_source: str
    classification_confidence: str
    policy_id: str
    policy_version: int
    policy_label: str
    policy_action: str
    policy_reason: str
    creative_enabled: bool

    def to_dict(self) -> dict[str, object]:
        return {
            "asset_class": self.asset_class,
            "classification_source": self.classification_source,
            "classification_confidence": self.classification_confidence,
            "policy_id": self.policy_id,
            "policy_version": self.policy_version,
            "policy_label": self.policy_label,
            "policy_action": self.policy_action,
            "policy_reason": self.policy_reason,
            "creative_enabled": self.creative_enabled,
        }


def load_policy_set(path: Path | None = None) -> PolicySet:
    source = (path or DEFAULT_PROFILE_SET_PATH).resolve()
    raw = source.read_bytes()
    payload = json.loads(raw.decode("utf-8"))
    if payload.get("schema_version") != 1:
        raise ValueError("Unsupported texture policy profile schema")
    profile_set_id = str(payload.get("profile_set_id", "")).strip()
    profile_set_version = payload.get("profile_set_version")
    if not profile_set_id or not isinstance(profile_set_version, int) or profile_set_version < 1:
        raise ValueError("Texture policy profile set id/version is invalid")

    profiles: dict[str, PolicyProfile] = {}
    for row in payload.get("profiles", []):
        profile_id = str(row.get("id", "")).strip()
        version = row.get("version")
        label = str(row.get("label", "")).strip()
        action = str(row.get("action", "")).strip()
        asset_classes = tuple(str(value).strip() for value in row.get("asset_classes", []))
        if (
            not profile_id
            or profile_id in profiles
            or not isinstance(version, int)
            or version < 1
            or not label
            or action not in ALLOWED_ACTIONS
            or not asset_classes
            or any(not value for value in asset_classes)
        ):
            raise ValueError(f"Invalid or duplicate texture policy profile: {profile_id!r}")
        profiles[profile_id] = PolicyProfile(
            id=profile_id,
            version=version,
            label=label,
            action=action,
            creative_enabled=bool(row.get("creative_enabled", False)),
            asset_classes=asset_classes,
        )

    required = {FAITHFUL_PROFILE_ID, NATIVE_LAYOUT_PROFILE_ID, UNSUPPORTED_PROFILE_ID}
    if not required.issubset(profiles):
        raise ValueError("Texture policy profile set is missing a required safe route")
    expected_actions = {
        FAITHFUL_PROFILE_ID: "enhance",
        NATIVE_LAYOUT_PROFILE_ID: "keep-original",
        UNSUPPORTED_PROFILE_ID: "unsupported",
    }
    if any(profiles[profile_id].action != action for profile_id, action in expected_actions.items()):
        raise ValueError("A required safe route has an unexpected action")
    if any(profile.creative_enabled for profile in profiles.values()):
        raise ValueError("Creative processing cannot be enabled in the restoration foundation")
    return PolicySet(
        id=profile_set_id,
        version=profile_set_version,
        sha256=hashlib.sha256(raw).hexdigest(),
        profiles=profiles,
    )


def _prefix(texture_name: str) -> str:
    stripped = texture_name.strip()
    return stripped.split(maxsplit=1)[0].casefold() if stripped else ""


def _protected_asset_class(prefix: str) -> str:
    if prefix in {"effect", "eff", "jobabi", "lf01", "lf02", "lf03"}:
        return "effects-particles"
    if prefix in {"menu", "font", "menumap", "ex_data"} or prefix.startswith(
        ("ex2_data", "ex3_data")
    ):
        return "interface-map"
    if prefix in {
        "sea",
        "moon",
        "star",
        "suny",
        "clod",
        "mist",
        "fine",
        "dust",
        "dryw",
        "smk",
    }:
        return "water-sky-weather"
    if prefix == "bird":
        return "animated-environment"
    if prefix == "cubemap":
        return "reflection-map"
    return "unclassified"


def route_texture(
    texture: TextureBlockInfo,
    policy_set: PolicySet,
    *,
    source_data: bytes | None = None,
    selection_policy: str = DEFAULT_SELECTION_POLICY,
) -> TexturePolicyRoute:
    selection_policy = require_selection_policy(selection_policy)
    category, eligibility_reason = cleaner_eligibility(texture)
    if category == "eligible":
        prefix = _prefix(texture.texture_name)
        asset_class = (
            "zone-material" if prefix == "model" else _protected_asset_class(prefix)
        )
        profile = policy_set.profiles[FAITHFUL_PROFILE_ID]
        policy_reason = (
            "The texture storage format has a dimension-changing writer; semantic "
            "protection is disabled for the broad empirical build."
        )
        confidence = "contract"
        classification_source = "texture-name-prefix-and-format-contract"
    elif category == "ignored-original":
        prefix = _prefix(texture.texture_name)
        asset_class = _protected_asset_class(prefix)
        profile = policy_set.profiles[NATIVE_LAYOUT_PROFILE_ID]
        policy_reason = (
            "This reviewed native special-asset layout is deliberately kept at its "
            "original resolution and excluded from enhancement counts."
        )
        confidence = "contract"
        classification_source = "reviewed-native-layout-contract"
    elif category == "unsupported-processing":
        prefix = _prefix(texture.texture_name)
        asset_class = (
            "zone-material" if prefix == "model" else _protected_asset_class(prefix)
        )
        profile = policy_set.profiles[UNSUPPORTED_PROFILE_ID]
        policy_reason = (
            "Its format has no implemented dimension-changing enhancement path. "
            "A lossless no-op codec may still be available."
        )
        confidence = "contract"
        classification_source = "texture-name-prefix-and-format-contract"
    else:
        asset_class = _protected_asset_class(_prefix(texture.texture_name))
        profile = policy_set.profiles[UNSUPPORTED_PROFILE_ID]
        policy_reason = "Protected by the conservative classifier; no specialized policy is approved."
        confidence = "contract" if asset_class != "unclassified" else "unknown"
        classification_source = "texture-name-prefix-and-format-contract"
    if asset_class not in profile.asset_classes:
        raise ValueError(f"Policy {profile.id} does not permit asset class {asset_class}")
    return TexturePolicyRoute(
        category=category,
        eligibility_reason=eligibility_reason,
        asset_class=asset_class,
        classification_source=classification_source,
        classification_confidence=confidence,
        policy_id=profile.id,
        policy_version=profile.version,
        policy_label=profile.label,
        policy_action=profile.action,
        policy_reason=policy_reason,
        creative_enabled=profile.creative_enabled,
    )


def summarize_policy_routes(
    routes: list[TexturePolicyRoute],
    policy_set: PolicySet,
    selection_policy: str = DEFAULT_SELECTION_POLICY,
) -> dict[str, object]:
    selection_policy = require_selection_policy(selection_policy)
    return {
        "profile_set_id": policy_set.id,
        "profile_set_version": policy_set.version,
        "profile_set_sha256": effective_policy_sha256(policy_set, selection_policy),
        "selection_policy": selection_policy,
        "action_counts": dict(sorted(Counter(route.policy_action for route in routes).items())),
        "asset_class_counts": dict(sorted(Counter(route.asset_class for route in routes).items())),
        "profile_counts": dict(sorted(Counter(route.policy_id for route in routes).items())),
        "profile_labels": {
            profile_id: profile.label for profile_id, profile in sorted(policy_set.profiles.items())
        },
        "creative_enabled": any(route.creative_enabled for route in routes),
    }
