from __future__ import annotations

import json

import pytest

from ffxi_texture_lab.texture_review_template import (
    TextureReviewItem,
    TextureReviewVariant,
    render_texture_review,
)


def _item(key: str = "one") -> TextureReviewItem:
    return TextureReviewItem(
        key=key,
        name="Named texture",
        metadata=("DXT3", "64×64"),
        variants=(
            TextureReviewVariant("old", "Original", "old-combined.png", "old-alpha.png", "old-rgb.png"),
            TextureReviewVariant("new", "Candidate", "new-combined.png", "new-alpha.png", "new-rgb.png"),
        ),
    )


def test_standard_review_contract_is_global_collapsible_and_checker_free() -> None:
    page = render_texture_review([_item(), _item("two")], title="Review", intro="Inspect it")
    assert page.count('class="texture-box"') == 2
    assert page.index('data-layer="combined"') < page.index('data-layer="alpha"') < page.index('data-layer="rgb"')
    assert 'data-layer="combined" open' in page
    assert all(f'data-zoom="{zoom}"' in page for zoom in (100, 300, 500, 700))
    assert 'data-mode="wipe" aria-pressed="true"' in page
    assert 'data-mode="side"' in page and 'data-mode="tile"' in page
    assert "setPointerCapture" in page and "synchronizeSplit" in page
    assert "checkerboard" not in page.lower()
    payload = json.loads(page.split('<script id="texture-review-data" type="application/json">', 1)[1].split("</script>", 1)[0])
    assert payload["items"][0]["variants"][0]["combined"] == "old-combined.png"


def test_standard_review_rejects_candidate_drift_between_textures() -> None:
    bad = TextureReviewItem(
        key="bad", name="Bad", metadata=(),
        variants=(
            TextureReviewVariant("old", "Original", "a", "b", "c"),
            TextureReviewVariant("other", "Other", "d", "e", "f"),
        ),
    )
    with pytest.raises(ValueError, match="same candidates"):
        render_texture_review([_item(), bad], title="Review", intro="Inspect it")
