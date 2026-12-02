# PBRFusion 4 (normal maps, optional)

Texture Foundry's experimental normal maps use PBRFusion 4 by NightRaven109
(https://huggingface.co/NightRaven109/PBRFusion4), licensed under the Apache License 2.0
(https://www.apache.org/licenses/LICENSE-2.0). The model is not shipped with Texture Foundry: it is
downloaded from Hugging Face when someone first turns normal maps on, and checked against its pinned size
and SHA-256 (`83c53a5566bc7c114f17fb15baac14cc6a1f7b40cd16f72a41da5aa43c065609`).

The model-loading and one-step depth call in `src/ffxi_texture_lab/normal_maps.py` follow the PBRFusion 4
ComfyUI node by Night1099 (https://github.com/Night1099/COMFYUI-PBRFusion4), Apache License 2.0. PBRFusion 4
builds on Lotus (https://github.com/EnVision-Research/Lotus), Apache License 2.0.

## Converted for DirectML (graphics cards that are not NVIDIA)

On cards that are not NVIDIA, Texture Foundry downloads PBRFusion 4 converted to one ONNX graph instead:
`pbrfusion4-depth-fp16.onnx` and its weights `pbrfusion4-depth-fp16.onnx.data`, from Texture Foundry's GitHub
release `models-1` (https://github.com/KraturLabs/Texture-Foundry/releases/tag/models-1), checked against their
pinned sizes and SHA-256 values in `src/ffxi_texture_lab/download_models.py`.

This is a modified form of PBRFusion 4, distributed under the same Apache License 2.0. It was changed as follows by
`scripts/export-normal-map-onnx.py`: the VAE encoder, the single UNet step (with the empty prompt and the depth task
fixed) and the VAE decoder were traced into one graph with half-precision weights, and attention was computed in
slices of queries (the same arithmetic in less memory). The weights themselves are PBRFusion 4's, unchanged
apart from that precision. Its heights matched PBRFusion 4 on CUDA within 0.31° mean normal angle on real
textures when it was made.
