from __future__ import annotations

import importlib.abc
import os
import sys


class _BlockedGpuImportFinder(importlib.abc.MetaPathFinder):
    _blocked = {
        "torch",
        "torchvision",
        "spandrel",
        "diffusers",
        "transformers",
        "accelerate",
        "huggingface_hub",
    }

    def find_spec(self, fullname: str, path, target=None):
        if fullname.partition(".")[0] in self._blocked:
            raise ImportError(
                f"The fast verification lane imported GPU/model package '{fullname}'. "
                "Move this test to the full lane or remove the heavyweight import."
            )
        return None


if os.environ.get("FFXI_TEXTURE_LAB_BLOCK_GPU_IMPORTS") == "1":
    sys.meta_path.insert(0, _BlockedGpuImportFinder())
