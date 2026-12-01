"""Shared, offline HTML renderer for project texture reviews.

The renderer deliberately keeps review behavior in one place.  Generators only
provide named textures, candidate labels, and the three review planes.
"""
from __future__ import annotations

import html
import json
from dataclasses import dataclass
from typing import Iterable, Mapping, Sequence


@dataclass(frozen=True)
class TextureReviewVariant:
    key: str
    label: str
    combined_url: str
    alpha_url: str
    rgb_url: str


@dataclass(frozen=True)
class TextureReviewItem:
    key: str
    name: str
    metadata: Sequence[str]
    variants: Sequence[TextureReviewVariant]


def _json_for_script(value: object) -> str:
    return json.dumps(value, ensure_ascii=False, separators=(",", ":")).replace(
        "</", "<\\/"
    )


def _validate(items: Sequence[TextureReviewItem]) -> tuple[str, ...]:
    if not items:
        raise ValueError("A texture review needs at least one texture.")
    expected = tuple(variant.key for variant in items[0].variants)
    if len(expected) < 2 or len(set(expected)) != len(expected):
        raise ValueError("A texture review needs at least two uniquely keyed candidates.")
    for item in items:
        keys = tuple(variant.key for variant in item.variants)
        if keys != expected:
            raise ValueError(
                "Every texture must provide the same candidates in the same order."
            )
        for variant in item.variants:
            if not all(
                (variant.combined_url, variant.alpha_url, variant.rgb_url)
            ):
                raise ValueError(
                    f"Texture {item.name!r} candidate {variant.label!r} is missing a review plane."
                )
    return expected


def render_texture_review(
    items: Iterable[TextureReviewItem],
    *,
    title: str,
    intro: str,
    default_left: str | None = None,
    default_right: str | None = None,
    decisions: Mapping[str, str] | None = None,
    storage_key: str = "ffxi-texture-review-v1",
) -> str:
    """Render the standard project texture-review webpage.

    ``combined_url`` is the in-game/material-aware appearance plane when one is
    available.  Callers without that knowledge must pass an opaque RGB preview,
    never a transparent RGBA image over a checkerboard.
    """

    prepared = tuple(items)
    candidate_keys = _validate(prepared)
    left = default_left if default_left in candidate_keys else candidate_keys[0]
    right = default_right if default_right in candidate_keys else candidate_keys[1]
    payload = {
        "items": [
            {
                "key": item.key,
                "name": item.name,
                "metadata": list(item.metadata),
                "variants": [
                    {
                        "key": variant.key,
                        "label": variant.label,
                        "combined": variant.combined_url,
                        "alpha": variant.alpha_url,
                        "rgb": variant.rgb_url,
                    }
                    for variant in item.variants
                ],
            }
            for item in prepared
        ],
        "defaultLeft": left,
        "defaultRight": right,
        "decisions": dict(decisions or {}),
        "storageKey": storage_key,
    }
    cards = "".join(
        f"""
      <article class="texture-box" data-texture-key="{html.escape(item.key, quote=True)}">
        <header class="texture-heading">
          <div><p class="eyebrow">Texture {index}</p><h2>{html.escape(item.name)}</h2></div>
          <div class="metadata">{''.join(f'<span>{html.escape(str(value))}</span>' for value in item.metadata)}</div>
        </header>
        <details class="layer-frame" data-layer="combined" open>
          <summary><span>Combined</span><small>Game appearance</small></summary>
          <div class="review-plane" tabindex="0" role="slider" aria-label="Combined comparison divider" aria-valuemin="0" aria-valuemax="100" aria-valuenow="50"></div>
        </details>
        <details class="layer-frame" data-layer="alpha">
          <summary><span>Alpha mask</span><small>Opacity only</small></summary>
          <div class="review-plane" tabindex="0" role="slider" aria-label="Alpha comparison divider" aria-valuemin="0" aria-valuemax="100" aria-valuenow="50"></div>
        </details>
        <details class="layer-frame" data-layer="rgb">
          <summary><span>RGB layer</span><small>Color without transparency</small></summary>
          <div class="review-plane" tabindex="0" role="slider" aria-label="RGB comparison divider" aria-valuemin="0" aria-valuemax="100" aria-valuenow="50"></div>
        </details>
        <div class="decision-area" hidden></div>
      </article>"""
        for index, item in enumerate(prepared, start=1)
    )
    return f"""<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>{html.escape(title)}</title>
<style>
:root{{--bg:#0d1218;--panel:#151e27;--raised:#1b2732;--line:#344555;--text:#edf4f8;--muted:#a9bac7;--accent:#f2ca72;--split:50%;--zoom:1}}
*{{box-sizing:border-box}}html{{color-scheme:dark}}body{{margin:0;background:var(--bg);color:var(--text);font:15px/1.5 system-ui,-apple-system,"Segoe UI",sans-serif}}
.page-header,main{{width:min(1500px,calc(100% - 2rem));margin:auto}}.page-header{{padding:2rem 0 1.1rem}}h1{{margin:0;font-size:clamp(1.8rem,4vw,3.3rem)}}.intro{{max-width:75ch;color:var(--muted)}}
.toolbar{{position:sticky;top:0;z-index:20;display:flex;flex-wrap:wrap;gap:.7rem;align-items:end;padding:.75rem max(1rem,calc((100vw - 1500px)/2));border-block:1px solid var(--line);background:#0d1218f2;backdrop-filter:blur(14px)}}
.control{{display:grid;gap:.25rem}}.control>span{{color:var(--muted);font-size:.72rem;font-weight:750;text-transform:uppercase;letter-spacing:.08em}}select,button{{min-height:2.45rem;border:1px solid var(--line);border-radius:.55rem;background:#111923;color:var(--text);padding:.5rem .7rem;font:inherit}}button{{cursor:pointer}}button[aria-pressed="true"]{{border-color:var(--accent);background:#3c3423;color:#fff4d8}}
.button-group{{display:flex;gap:.35rem}}.spacer{{flex:1}}main{{padding:1rem 0 5rem}}.texture-box{{overflow:clip;margin:1rem 0 1.5rem;border:1px solid var(--line);border-radius:.85rem;background:var(--panel)}}
.texture-heading{{display:flex;justify-content:space-between;gap:1rem;align-items:end;padding:1rem 1.1rem;background:var(--raised)}}.eyebrow{{margin:0;color:var(--accent);font-size:.7rem;font-weight:800;letter-spacing:.1em;text-transform:uppercase}}h2{{margin:.15rem 0 0;font-size:1.2rem}}.metadata{{display:flex;flex-wrap:wrap;justify-content:end;gap:.4rem;color:var(--muted);font-size:.76rem}}.metadata span{{padding:.3rem .48rem;border:1px solid var(--line);border-radius:.4rem;background:#10171f}}
.layer-frame{{border-top:1px solid var(--line)}}summary{{display:flex;justify-content:space-between;align-items:center;gap:1rem;padding:.8rem 1rem;cursor:pointer;font-weight:750;background:#121a22}}summary small{{color:var(--muted);font-weight:500}}summary:hover{{background:#18232d}}
.review-plane{{position:relative;overflow:auto;min-height:18rem;max-height:78vh;background:#080c10;touch-action:none;cursor:ew-resize;outline:none}}.review-plane:focus-visible{{box-shadow:inset 0 0 0 2px var(--accent)}}
.zoom-canvas{{position:relative;width:calc(100% * var(--zoom));min-width:100%;aspect-ratio:var(--ratio,1);overflow:hidden;background:#080c10}}.review-image{{position:absolute;inset:0;width:100%;height:100%;display:block;object-fit:contain;image-rendering:auto;user-select:none;pointer-events:none}}.review-image.right{{clip-path:inset(0 0 0 var(--split))}}.divider{{position:absolute;z-index:3;top:0;bottom:0;left:var(--split);width:2px;transform:translateX(-1px);background:var(--accent);box-shadow:0 0 0 1px #0009;pointer-events:none}}
.side-grid,.tile-grid{{display:grid;grid-template-columns:1fr 1fr;gap:1px;width:calc(100% * var(--zoom));min-width:100%;background:var(--line)}}.side-pane,.tile-pane{{position:relative;min-width:0;aspect-ratio:var(--ratio,1);overflow:hidden;background:#080c10}}.side-pane img{{width:100%;height:100%;display:block;object-fit:contain;user-select:none}}.tile-pane{{background-repeat:repeat;background-position:center;background-size:33.333333% 33.333333%}}.pane-label{{position:absolute;z-index:2;left:.5rem;top:.5rem;padding:.22rem .4rem;border-radius:.3rem;background:#000b;color:#fff;font-size:.7rem}}
.decision-area{{padding:.8rem 1rem;border-top:1px solid var(--line)}}.decision-area label{{display:inline-flex;align-items:center;gap:.35rem;margin-right:.8rem}}.decision-status{{color:var(--muted);margin-left:.5rem}}
@media(max-width:720px){{.texture-heading{{align-items:start;flex-direction:column}}.metadata{{justify-content:start}}.toolbar{{position:sticky}}.review-plane{{min-height:12rem}}}}
</style></head><body>
<header class="page-header"><p class="eyebrow">FFXI Texture Foundry</p><h1>{html.escape(title)}</h1><p class="intro">{html.escape(intro)}</p></header>
<section class="toolbar" aria-label="Global texture review controls">
  <label class="control"><span>Left</span><select id="leftCandidate" aria-label="Left candidate"></select></label>
  <label class="control"><span>Right</span><select id="rightCandidate" aria-label="Right candidate"></select></label>
  <div class="control"><span>Zoom</span><div class="button-group" id="zoomControls">{''.join(f'<button data-zoom="{value}" aria-pressed="{str(value == 100).lower()}">{value}%</button>' for value in (100,300,500,700))}</div></div>
  <div class="control"><span>View</span><div class="button-group" id="modeControls"><button data-mode="wipe" aria-pressed="true">Wipe</button><button data-mode="side" aria-pressed="false">Side by side</button><button data-mode="tile" aria-pressed="false">3×3 seams</button></div></div>
  <span class="spacer"></span><button id="exportDecisions" hidden>Export decisions</button>
</section>
<main>{cards}</main>
<script id="texture-review-data" type="application/json">{_json_for_script(payload)}</script>
<script>
const reviewData=JSON.parse(document.querySelector('#texture-review-data').textContent);
const itemByKey=new Map(reviewData.items.map(item=>[item.key,item]));
const firstVariants=reviewData.items[0].variants,leftSelect=document.querySelector('#leftCandidate'),rightSelect=document.querySelector('#rightCandidate');
for(const select of [leftSelect,rightSelect]){{for(const variant of firstVariants){{const option=document.createElement('option');option.value=variant.key;option.textContent=variant.label;select.append(option)}}}}
leftSelect.value=reviewData.defaultLeft;rightSelect.value=reviewData.defaultRight;
let mode='wipe',zoom=100,split=50;
function variant(item,key){{return item.variants.find(candidate=>candidate.key===key)}}
function setPressed(group,attribute,value){{group.querySelectorAll('button').forEach(button=>button.setAttribute('aria-pressed',String(button.dataset[attribute]===String(value))))}}
function imageMarkup(url,label,side=''){{const image=document.createElement('img');image.className='review-image '+side;image.src=url;image.alt=label;image.draggable=false;return image}}
function renderPlane(plane){{if(!plane.closest('details').open)return;const item=itemByKey.get(plane.closest('.texture-box').dataset.textureKey),layer=plane.closest('details').dataset.layer,left=variant(item,leftSelect.value),right=variant(item,rightSelect.value),leftUrl=left[layer],rightUrl=right[layer];plane.replaceChildren();plane.dataset.rendered='true';plane.setAttribute('aria-valuenow',String(Math.round(split)));plane.style.setProperty('--split',split+'%');plane.style.setProperty('--zoom',String(zoom/100));
  const probe=new Image();probe.onload=()=>{{const ratio=probe.naturalWidth&&probe.naturalHeight?probe.naturalWidth/probe.naturalHeight:1;plane.style.setProperty('--ratio',String(ratio))}};probe.src=leftUrl;
  if(mode==='wipe'){{const canvas=document.createElement('div');canvas.className='zoom-canvas';canvas.append(imageMarkup(leftUrl,left.label+' '+layer),imageMarkup(rightUrl,right.label+' '+layer,'right'));const divider=document.createElement('span');divider.className='divider';canvas.append(divider);plane.append(canvas)}}
  else{{const grid=document.createElement('div');grid.className=mode==='tile'?'tile-grid':'side-grid';for(const [candidate,url] of [[left,leftUrl],[right,rightUrl]]){{const pane=document.createElement('div');pane.className=mode==='tile'?'tile-pane':'side-pane';const label=document.createElement('span');label.className='pane-label';label.textContent=candidate.label;pane.append(label);if(mode==='tile')pane.style.backgroundImage='url("'+url.replaceAll('"','%22')+'")';else pane.append(imageMarkup(url,candidate.label+' '+layer));grid.append(pane)}}plane.append(grid)}}
}}
function renderOpenPlanes(){{document.querySelectorAll('.review-plane').forEach(renderPlane)}}
function synchronizeSplit(value){{split=Math.max(0,Math.min(100,value));document.querySelectorAll('.review-plane').forEach(plane=>{{plane.style.setProperty('--split',split+'%');plane.setAttribute('aria-valuenow',String(Math.round(split)))}})}}
function splitFromPointer(event,plane){{const canvas=plane.querySelector('.zoom-canvas');if(!canvas)return;const box=canvas.getBoundingClientRect();synchronizeSplit(((event.clientX-box.left)/box.width)*100)}}
document.querySelectorAll('.review-plane').forEach(plane=>{{plane.addEventListener('pointerdown',event=>{{if(mode!=='wipe')return;plane.setPointerCapture(event.pointerId);splitFromPointer(event,plane)}});plane.addEventListener('pointermove',event=>{{if(mode==='wipe'&&plane.hasPointerCapture(event.pointerId))splitFromPointer(event,plane)}});plane.addEventListener('keydown',event=>{{if(mode!=='wipe'||!['ArrowLeft','ArrowRight','Home','End'].includes(event.key))return;event.preventDefault();synchronizeSplit(event.key==='Home'?0:event.key==='End'?100:split+(event.key==='ArrowLeft'?-2:2))}})}});
document.querySelectorAll('.layer-frame').forEach(details=>details.addEventListener('toggle',()=>{{if(details.open)renderPlane(details.querySelector('.review-plane'))}}));
[leftSelect,rightSelect].forEach(select=>select.addEventListener('change',renderOpenPlanes));
document.querySelector('#zoomControls').addEventListener('click',event=>{{const value=event.target.dataset.zoom;if(!value)return;zoom=Number(value);setPressed(event.currentTarget,'zoom',value);renderOpenPlanes()}});
document.querySelector('#modeControls').addEventListener('click',event=>{{const value=event.target.dataset.mode;if(!value)return;mode=value;setPressed(event.currentTarget,'mode',value);renderOpenPlanes()}});
const decisionEntries=Object.entries(reviewData.decisions),decisionState=JSON.parse(localStorage.getItem(reviewData.storageKey)||'{{}}');
if(decisionEntries.length){{document.querySelectorAll('.texture-box').forEach(box=>{{const area=box.querySelector('.decision-area');area.hidden=false;for(const [key,label] of decisionEntries){{const wrapper=document.createElement('label'),input=document.createElement('input');input.type='radio';input.name='decision-'+box.dataset.textureKey;input.value=key;input.checked=decisionState[box.dataset.textureKey]===key;input.addEventListener('change',()=>{{decisionState[box.dataset.textureKey]=key;localStorage.setItem(reviewData.storageKey,JSON.stringify(decisionState))}});wrapper.append(input,label);area.append(wrapper)}}}});const exportButton=document.querySelector('#exportDecisions');exportButton.hidden=false;exportButton.addEventListener('click',()=>{{const link=document.createElement('a');link.href=URL.createObjectURL(new Blob([JSON.stringify(decisionState,null,2)],{{type:'application/json'}}));link.download='texture-review-decisions.json';link.click();setTimeout(()=>URL.revokeObjectURL(link.href),500)}})}}
renderOpenPlanes();
</script></body></html>"""


__all__ = [
    "TextureReviewItem",
    "TextureReviewVariant",
    "render_texture_review",
]
