# Third-party notices

FFXI Texture Foundry is licensed under the GNU General Public License v3.0 (see `LICENSE`). It
includes, or installs during setup, the following third-party software. Each keeps its own licence.

## Included in the download

| Component | Licence | Where its notice is |
| --- | --- | --- |
| .NET runtime and Windows Desktop runtime (WPF) | MIT, © .NET Foundation and Contributors | `licenses\dotnet-LICENSE.txt` and `licenses\dotnet-THIRD-PARTY-NOTICES.txt` |
| Microsoft.Data.Sqlite | MIT, © .NET Foundation and Contributors | Same MIT licence as .NET: `licenses\dotnet-LICENSE.txt` |
| SQLitePCLRaw | Apache-2.0, Copyright 2014-2024 SourceGear, LLC | `licenses\Apache-2.0.txt` |
| SQLite (`e_sqlite3.dll`) | Public domain | None required |
| texconv (DirectXTex) | MIT, © Microsoft Corporation | Below |
| Python 3.13 | Python Software Foundation License | `runtime\python\tools\LICENSE.txt` |
| Pillow and NumPy | MIT-CMU; BSD-3-Clause with bundled MIT, Zlib, 0BSD and CC0 parts | Inside each wheel in `runtime\wheels` |
| Geist and Geist Mono fonts | SIL Open Font License 1.1 | `app\Assets\Fonts\Geist-OFL.txt` |
| PBRify V4, HDCube3 and TextureDAT2 models | CC0, HDcube Model License, CC BY 4.0 | `models\MODEL_NOTICES.md` and `models\HDCUBE3_LICENSE.txt` |

## Downloaded during setup or first use

The installer downloads PyTorch and torchvision (BSD-style licences), the NVIDIA CUDA libraries that come
with them (NVIDIA licence terms), Spandrel (MIT), diffusers, transformers and safetensors (Apache-2.0),
OpenCV (Apache-2.0) and their dependencies from PyPI and the PyTorch package index. Turning on
normal maps downloads the PBRFusion 4 model (Apache-2.0, see `models\PBRFUSION4_NOTICE.md`). These are
fetched onto your PC rather than shipped in the download, and each package's licence is in its folder of
the setup environment.

## texconv (DirectXTex)

```
The MIT License (MIT)

Copyright (c) Microsoft Corporation.

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and
associated documentation files (the "Software"), to deal in the Software without restriction, including
without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the
following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial
portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT
LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO
EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER
IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE
USE OR OTHER DEALINGS IN THE SOFTWARE.
```
