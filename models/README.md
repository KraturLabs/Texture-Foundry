# Models

Model weights are not stored in Git. Releases include the three enhancement models, and a source
checkout downloads them from their official publishers during setup.

The enhancement models:

```text
models/pbrify/4x-PBRify_UpscalerV4.safetensors
models/character-upscaler-detour/4xHDcube3_500k.pth
models/character-upscaler-detour/4xTextureDAT2_otf.safetensors
```

The optional **Make normal maps** setting on the Enhance page uses PBRFusion 4
(NightRaven109/PBRFusion4, Apache-2.0, 4.3 GB). It is not included in releases; the app offers to
download it the first time you turn normal maps on.

```text
models/pbrfusion4/PBRFusion4.safetensors
```

From a source checkout, download them with:

```powershell
.\.venv\Scripts\python.exe -m ffxi_texture_lab.download_models --only production
.\.venv\Scripts\python.exe -m ffxi_texture_lab.download_models --only normal-maps
```

Licences and credits for each model are in [`MODEL_NOTICES.md`](MODEL_NOTICES.md).
