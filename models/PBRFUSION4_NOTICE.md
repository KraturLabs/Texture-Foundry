# PBRFusion 4 (normal maps, optional)

Texture Foundry's experimental normal maps use PBRFusion 4 by NightRaven109
(https://huggingface.co/NightRaven109/PBRFusion4), licensed under the Apache License 2.0
(https://www.apache.org/licenses/LICENSE-2.0). The model is not shipped with Texture Foundry: it is
downloaded from Hugging Face when someone first turns normal maps on, and checked against its pinned size
and SHA-256 (`83c53a5566bc7c114f17fb15baac14cc6a1f7b40cd16f72a41da5aa43c065609`).

The model-loading and one-step depth call in `src/ffxi_texture_lab/normal_maps.py` follow the PBRFusion 4
ComfyUI node by Night1099 (https://github.com/Night1099/COMFYUI-PBRFusion4), Apache License 2.0. PBRFusion 4
builds on Lotus (https://github.com/EnVision-Research/Lotus), Apache License 2.0.
