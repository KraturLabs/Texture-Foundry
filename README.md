# FFXI Texture Foundry

Make your own HD texture packs for Final Fantasy XI.

Texture Foundry upscales the game's textures with AI models on your own PC and turns the results
into texture packs that load through [XIPivot](https://github.com/HealsCodes/XIPivot). Pick the
zones, characters and gear you care about, choose how you want them to look, and play. Your
original game files are never changed, and you can go back to the original textures at any time.

### [⬇ Download the latest version of Texture Foundry](https://github.com/KraturLabs/Texture-Foundry/releases/latest)

For Windows 11 with an NVIDIA graphics card, or an AMD one as a preview. See
[Requirements](#requirements) and [Install](#install), or [Updating](#updating-from-an-earlier-version) if
you already use it.

![An original Bastok wall texture next to the same texture enhanced at 4x](docs/assets/screenshots/before-after-brick-wall.png)

## What it does

- **Pick what to enhance:** one zone, whole regions, characters, equipment or monsters.
- **Choose the look:** 2x, 3x or 4x, with Standard or Enhanced Color. **Compare Samples** shows each
  option on real textures from your game before you start.
- **Enhance at your own pace:** stop whenever you need to and continue later. Finished files are kept.
- **Mix and match with Packs:** combine scenery from one run with characters from another, and
  switch packs without enhancing anything again.
- **Experiment with Models:** compare upscaling models side by side, add your own, and choose which
  ones Enhance uses.
- **Play with it:** Texture Foundry connects to XIPivot in Ashita or Windower for you.
- **One copy for every install:** each enhanced texture is stored once and shared with every FFXI
  installation you turn on.
- **Normal maps (experimental):** give walls, floors and rocks the appearance of surface depth with
  lighting mods such as [XIris](https://github.com/KraturLabs/XIris).

## Requirements

- Windows 11, 64-bit
- A graphics card with a current driver:
  - **NVIDIA:** enhancement runs on CUDA and needs driver 580 or newer. 8 GB of video memory or more is recommended, and the
    Enhance page tells you if your card is too small for any of the game's textures.
    Cards older than the RTX 20 / GTX 16 series (GTX 900 and 1000, Titan V) are too old for the CUDA
    build, so setup gives them the DirectML path below instead.
  - **AMD (preview), including the graphics built into AMD processors:** enhancement, Custom Models
    and normal maps run through DirectML. Results match NVIDIA's full-precision output within 5 colour
    levels (usually 2), closer than NVIDIA's own faster mode comes to it.
    DirectML needs several times more video memory for large textures, so on an 8 GB card about 1 % of
    the game's textures (mostly 512×512 ones) stay original; the Enhance page tells you how many.
    Processor graphics work but are much slower.
  - Other DirectX 12 cards, such as Intel, use the AMD path but haven't been tested.
- About 10 GB free on your C: drive during setup for NVIDIA cards, less for others. The runtime goes
  there (about 3 GB installed for NVIDIA), wherever you put Texture Foundry itself
- Room for your enhanced textures in the Texture Foundry folder (4x uses the most)
- An installed copy of FFXI
- [XIPivot](https://github.com/HealsCodes/XIPivot) for Ashita or Windower, to see the textures in game

Python, .NET and the upscaling models come with the download; you don't need to install them.

## Install

1. Download the latest zip from the [Releases page](https://github.com/KraturLabs/Texture-Foundry/releases/latest).
2. Extract the whole folder somewhere permanent, for example `C:\Games\Texture Foundry`. Keep the
   path short (100 characters at most) and keep the folder: your enhanced textures live inside it.
   Don't use `Program Files`: Windows doesn't let apps save files there.
3. With an Internet connection, double-click **Install FFXI Texture Foundry.cmd**. It finds your
   graphics card, downloads the runtime for it (the NVIDIA/CUDA runtime is about 3 GB) and creates a
   desktop shortcut. On other cards it also converts the built-in models for DirectML, which takes a
   few minutes.
4. Open **FFXI Texture Foundry** from the desktop.

Texture Foundry isn't code-signed, so Windows may warn you when you start the installer. If it says
"Windows protected your PC", click **More info**, then **Run anyway**. If it shows "Open File - Security
Warning", click **Run**. The installer then marks its own files as trusted, so the app opens from the
desktop without these warnings.

If setup reports a problem, fix it and run the installer again. It repairs its own runtime, downloads
missing or damaged models again, and never touches your enhanced textures.

### Updating from an earlier version

Your enhanced textures live in the folder you installed into, so update that folder instead of
starting a new one:

1. Close Texture Foundry.
2. Extract the new zip anywhere, open the folder inside it, select everything and copy it into your
   existing Texture Foundry folder. Choose **Replace the files in the destination**.
3. Double-click **Install FFXI Texture Foundry.cmd** there again. It downloads the big runtime again
   only when that changed; your Library, packs and XIPivot connections stay as they are.

## How to use it

### 1. Libraries

Open **Libraries** and click **Add game**. Choose Ashita, Windower or Skip, then point it at your
FFXI folder. You can add more than one installation, connect a launcher later with **Add launcher**
under **Manage**, and set each game to **Enabled** or **Disabled**.

![The Libraries page with one FFXI installation](docs/assets/screenshots/libraries.png)

### 2. Select

Tick what you want to enhance. It's worth starting small, with a zone you know well or one set of
characters, and checking it in game before moving on to bigger sections.

![The Select page with world areas listed by region](docs/assets/screenshots/select.png)

### 3. Detail

Choose a **Scale** and a **Color**:

| Scale | |
| --- | --- |
| **2x** | The most compatible option and the safest choice for standard FFXI. |
| **3x** | More detail, using more texture memory. |
| **4x** | The highest resolution. FFXI's original texture-memory limits can cause crashes at this size. |

**Standard Color** stays close to the game's original colors; **Enhanced Color** makes them a little richer.

![The Detail page with the 2x, 3x and 4x choices](docs/assets/screenshots/detail.png)

Not sure which to pick? **Compare Samples** shows real textures from your game at every option.
Drag across the image to compare the original with the result.

![Compare Samples showing an original and an enhanced texture side by side](docs/assets/screenshots/compare-samples.png)

### 4. Enhance

Click **Start enhancement**. Big selections take a while, so stop whenever you like: finished files
are saved and the next run continues where you left off. If you want to play while it runs, tick
**Reduce GPU load while gaming** to leave the game more room.

![The Enhance page after a finished run](docs/assets/screenshots/enhance.png)

When it finishes, the new textures are used by every enabled game that's connected to XIPivot.
Connecting or disconnecting a launcher needs the game closed; Texture Foundry tells you if it's
still running.

## Packs

You don't have to settle on one look for everything. Each Enhance run saves its results as two
texture sets: **Environment** (zones and world objects) and **Everything Else** (characters,
equipment, monsters and effects). A pack pairs one of each, and the active pack is what you see in game.

Enhance creates a pack for you after each run. To mix things up, use **Create Pack** to combine sets
from different runs, for example 4x scenery with 2x characters, or Enhanced Color zones with
Standard Color gear. Then switch between packs with **Activate**. Nothing is enhanced again.

![The Packs page with an active pack and its two texture sets](docs/assets/screenshots/packs.png)

## Models

Texture Foundry isn't tied to one upscaler. On **Models** you can add your own 4x models (`.pth` or
`.safetensors`; ESRGAN, DAT or SPAN), use **Compare Models** to try two recipes side by side on the
same FFXI textures, blending two models 50/50 if you like, and choose what future runs use under
**Use for Enhance**. **Restore defaults** puts the standard setup back.

By default, Environment textures use **PBRify V4**, which brings out surface detail, and Everything
Else uses **HDCube3** and **TextureDAT2** blended evenly for a cleaner, more balanced image.

![Compare Models and Use for Enhance on the Models page](docs/assets/screenshots/models.png)

## Normal maps (experimental)

A normal map tells the lighting which way each tiny part of a surface faces. It doesn't change the
shape of anything; it changes how light falls across it. With a lighting mod that uses them, the
stones in a wall, cracks in a floor and grain in wood pick up light and shade from the light around
them, instead of looking flat and painted on. FFXI doesn't use normal maps on its own, so you'll need
a mod like that to see the difference.

[**XIris**](https://github.com/KraturLabs/XIris), our new renderer for FFXI with Direct3D 12,
ray-traced lighting and DLSS, uses these maps, and Texture Foundry can set them up for it.

![A wall texture with its normal map, height map, and the texture lit with the normal map](docs/assets/screenshots/normal-map-stone-wall.png)

To make them, tick **Make normal maps** on the Enhance page. Texture Foundry then makes a normal map
and a height map for each surface texture the game draws. They're made after each run, once per
texture, and kept. The first time, it asks to download the PBRFusion 4 model (4.3 GB).

- **The files:** plain PNGs in `work\Texture Foundry Normal Maps\<game>\...`, laid out like the
  game's ROM folders and named `<block> <texture> normal.png` and `<block> <texture> height.png`.
  They're links to a single stored copy, so they take no extra space. Normal maps use the DirectX
  convention; flip the green channel for OpenGL tools.
- **XIris:** if Texture Foundry finds XIris, it offers to connect it. You can also do this under
  **Settings…** → XIris Integration. It never changes XIris on its own: an existing materials folder
  is set aside only with your permission and put back when you disconnect.
- **Other packs and folders:** under **Settings…** → Texture Sources, you can also make maps for
  other active XIPivot texture packs (NextHD, for example), the game's original textures, or
  folders you add.

- **Your own maps (new in 1.1.1):** lay them out like the Normal Maps folder,
  `ROM\<folder>\<file>\<block> <texture> <word>.png`, and add the folder under **Settings…** → Texture
  Sources. The last word says what the file holds: `normal`, `height`, `roughness`, `smoothness`,
  `metallic`, `occlusion`, `emissive`, or a packed file named by its channels in red, green, blue, alpha
  order (`orm`, `arm`, `rma`, `mrao`, `meso`). Files match by DAT path and texture name, so one set fits
  any upscale. Your maps win over generated ones, a height without a normal gets a normal made from it
  (no AI), and they work with **Make normal maps** off. A tick box there also saves each texture's colour
  picture beside its maps, to paint on. XIris uses your normals today; it keeps its own roughness and
  metal for now.

These maps come straight from the AI model without hand correction. They work well on most walls,
floors and rocks and are less convincing on some surfaces.

![The Normal Maps settings window](docs/assets/screenshots/normal-maps-settings.png)

## Where your files are

| What | Where |
| --- | --- |
| Enhanced textures and their database | `work\storage` inside the app folder |
| Browsable pack folders | `work\Texture Foundry Packs` |
| Normal and height maps | `work\Texture Foundry Normal Maps` |
| Processing cache | `work\cache` |
| Catalog cache and your added models | `%LOCALAPPDATA%\FFXI Texture Foundry` |
| The setup runtime | a `.tf-…` folder in `C:\Users\Public` |

The **gear** button opens Options, where you can check your enhanced textures, clear the processing
cache, and find these folders.

## Turning it off or uninstalling

- **Turn a game off:** set it to **Disabled** in Libraries. Texture Foundry removes its XIPivot entry
  and your game looks as it did before.
- **Uninstall:** disable your games first, close the app, then delete the app folder, the `.tf-…`
  folder in `C:\Users\Public`, and `%LOCALAPPDATA%\FFXI Texture Foundry`.

Your original game files are never modified, so there is nothing to restore in the game folder.

## Good to know

- Some content stays original on purpose: the interface, maps, and texture formats that can't be
  rebuilt safely.
- Enhanced textures are checked after they're rebuilt; a file that doesn't pass is not used.
- 4x gives the highest resolution but uses the most of FFXI's texture memory. If you get crashes at
  4x, try 3x or 2x.
- Texture Foundry is a fan-made tool. It isn't affiliated with or endorsed by Square Enix.
  FINAL FANTASY XI is a registered trademark of Square Enix.

## Credits

Texture Foundry uses PBRify V4 (CC0), HDCube3 (HDcube Model License), TextureDAT2 (CC BY 4.0) and,
for normal maps, PBRFusion 4 (Apache-2.0). See [`models/MODEL_NOTICES.md`](models/MODEL_NOTICES.md)
for authors, sources and licence terms. In-game loading is done by
[XIPivot](https://github.com/HealsCodes/XIPivot).

## Licence

Texture Foundry is free software under the [GNU General Public License v3.0](LICENSE). The bundled
models, font and tools keep their own licences; see [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md). The licence covers the app, not the game's art:
packs you make are built from Square Enix's textures.

## For developers

You need Windows 11, Git, 64-bit Python 3.13, the .NET 10 SDK and an NVIDIA card. Release packages
also run on other cards through DirectML; see `requirements-directml.txt` and
`src/ffxi_texture_lab/onnx_export.py`.

```powershell
.\scripts\setup.ps1 -Models current -DownloadTexconv
dotnet run --project .\app\FFXITextureLab\FFXITextureLab.csproj
```

`.\scripts\verify-local.ps1` builds the app and runs the Core and Python tests.
`.\scripts\publish-user-release.ps1` builds the release package in the ignored `work\releases` folder.

| Path | Purpose |
| --- | --- |
| `app/` | The WPF app, its Core library and their tests (see [`app/README.md`](app/README.md)) |
| `src/ffxi_texture_lab/` | The Python worker that extracts, enhances and rebuilds textures |
| `tests/` | Python tests |
| `config/` | Catalog identity and policy data |
| `scripts/` | Setup, verification and publishing |
| `models/`, `tools/` | Downloaded models and texconv (not in Git) |
| `work/` | Your Library, cache and packages (not in Git) |

Don't delete `work/` to tidy up: it holds your Library and any unfinished runs.
