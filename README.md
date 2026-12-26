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
    and normal maps run through DirectML. Results match NVIDIA's full-precision output within 5 color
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
3. Double-click **Install FFXI Texture Foundry.cmd** there again. It reuses the existing runtime if it
   is healthy and compatible; your Library, packs and XIPivot connections stay as they are.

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

### Generate normal maps automatically

1. On **Enhance**, tick **Make normal maps**. The first time you do this, Texture Foundry asks to
   download the AI model (about 4.3 GB on NVIDIA or 1.9 GB with DirectML).
2. Enhance the textures you want. Texture Foundry generates normal and height maps in the
   background, after enhancement. Maps already made are kept.
3. Click **Settings…** next to **Make normal maps**. Under **Texture Sources**, you can also
   include other active XIPivot packs, original game textures, or a folder containing DAT files.

Generated maps may not look right on every surface. These maps are created by AI, not hand painted.

### Connect to XIris

1. On **Enhance**, click **Settings…** next to **Make normal maps**.
2. Under **XIris Integration**, click **Connect** beside your XIris installation. If it isn't listed,
   click **Locate XIris…** and select the folder containing XIris's d3d8.dll.
3. If XIris already has its own material folder, Texture Foundry asks whether to replace it. It saves
   your previous folder and restores it if you disconnect.
4. Wait until Enhance shows that the maps are ready, then restart FFXI.

XIris uses the maps directly through its material system. You don't need to create or activate
a separate XIPivot texture pack just to use custom material maps.

![The Normal & Material Maps settings window](docs/assets/screenshots/normal-maps-settings.png)

### Import your own material maps

You can replace generated maps with your own normal and height maps, or supply other material
maps. This changes how surfaces respond to lighting; it does not replace the base color (diffuse)
textures in the game's DAT files. Texture Foundry does not currently import replacement color PNGs.

**Example: customize one texture**

1. On **Enhance**, click **Open folder** next to **Make normal maps**. Find a texture in the
   generated maps. If you need its color image for reference, enable **Save color reference
   images** in **Settings…** and wait for Texture Foundry to save it.
2. Create a folder of your own outside the Texture Foundry folder, for example
   `Documents\My Custom Maps`. Copy the map you want to edit into it, keeping the ROM folders and
   the original map filename. Do not edit the files in Texture Foundry Normal Maps directly; they
   link to the app's saved maps.
3. Edit the copied image in your preferred image editor and save it with the same filename.
4. In **Enhance → Settings… → Texture Sources**, under **Extra texture packs or custom maps**,
   click **Add folder…** and select your custom folder. Selecting the ROM folder inside it works
   too. You do not need any DAT files in this folder.
5. Wait for the import to finish; the Settings window shows the result. If XIris is connected,
   restart FFXI.

**After editing a map again**, click **Import again** in the same Settings window, then restart FFXI.
Saving the file or restarting Texture Foundry does not import the changes.

For example, a custom normal map for a texture in ROM/1/31.DAT would look like this:

```text
Documents/
  My Custom Maps/             <- Select this folder
    ROM/
      1/
        31/
          042 kabe_0 normal.png
          042 kabe_0 height.png
```

Here, 042 is an example texture block number and kabe_0 is an example texture name. Use the
actual block number and name shown in the exported filename. The map folder is named 31, not
31.DAT. You can import just one map; you do not need to supply every map shown above.

Texture Foundry matches your maps to textures in its selected sources. If you haven't enhanced
the relevant texture, enable **Original game textures not replaced by a texture pack** in Settings,
or include the XIPivot pack that supplies that texture. **Make normal maps** can remain off if
you only want to import your own maps. If it is on, including the original game textures also
generates maps for all of them, which can take many hours. Your imported maps take priority over the
generated ones.

If a map is skipped, the Settings window says so and shows where to find the report with the reason
(`work\storage\normal-maps\imports-report.txt`).

#### Use your maps with your own base color

If you change a texture's base color in a DAT file, using a tool such as TexHammer, XIris sees it as
a new texture. Import your maps again so they match it:

1. Edit a copy of the DAT file. Do not edit files inside Texture Foundry's own pack; they can be
   linked to its saved textures.
2. Save the texture as DXT1 or DXT3. Maps do not work on textures in other formats.
3. Put the edited DAT in its own XIPivot pack, with priority over the Texture Foundry pack.
4. In **Settings…**, make sure **Other active XIPivot texture packs** is ticked, then click
   **Import again**. The result lists each pack whose texture received your maps; yours should be there.
5. Restart FFXI.

If your launcher isn't connected to Texture Foundry, add the folder with the edited DAT under
**Extra texture packs or custom maps** instead.

If the maps still don't show, turn on **Material Map Coverage** in XIris with **Reflection Strength**
at 0. Green textures have maps and red ones don't.

#### Supported map files

- PNG, TGA and TIFF images, at any size, in the same proportions as the texture.
- Filename endings: normal, height, roughness, smoothness (or gloss), metallic, occlusion, emissive.
- Packed maps use a filename ending that spells out the channels in red, green, blue, alpha order,
  such as orm (occlusion, roughness, metallic) or meso (metallic, emissive, smoothness, occlusion).
- Use the DirectX normal-map convention; if your editor exports OpenGL normals, invert the green
  channel. If you provide height without a normal map, Texture Foundry creates the normal map
  from that height without using AI.
- XIris uses your normal maps. Versions up to 1.0.15 also use your roughness maps; newer versions
  use their own roughness instead. Metallic and height data is prepared for XIris, but current
  versions do not use it. Occlusion and emissive maps are imported but not sent to XIris.

The maps and reference images can be found under `work\Texture Foundry Normal Maps`. They link to a
single stored copy, so they take no extra space there. Keep your edited copies outside that folder.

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
