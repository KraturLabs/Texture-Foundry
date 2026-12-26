[CmdletBinding()]
param(
    [string]$Version = '1.1.10',
    [string]$OutputRoot = 'work\releases'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$projectRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$outputBase = [IO.Path]::GetFullPath((Join-Path $projectRoot $OutputRoot))
$releaseName = "FFXI-Texture-Foundry-$Version-win-x64"
$stageRoot = Join-Path $outputBase $releaseName
$zipPath = Join-Path $outputBase "$releaseName.zip"
$appProject = Join-Path $projectRoot 'app\FFXITextureLab\FFXITextureLab.csproj'

if (Test-Path -LiteralPath $stageRoot) { throw "Release folder already exists; choose a new version: $stageRoot" }
if (Test-Path -LiteralPath $zipPath) { throw "Release archive already exists; choose a new version: $zipPath" }
New-Item -ItemType Directory -Path (Join-Path $stageRoot 'app') -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $stageRoot 'scripts') -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $stageRoot 'config') -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $stageRoot 'models') -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $stageRoot 'tools') -Force | Out-Null

Write-Host "Publishing self-contained Windows application to $stageRoot"
& dotnet publish $appProject `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    --output (Join-Path $stageRoot 'app')
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}
# The bundled .NET runtime's own licence and third-party notices, from the exact runtime pack published.
$deps = Get-Content -LiteralPath (Join-Path $stageRoot 'app\FFXI Texture Foundry.deps.json') -Raw
$runtimeVersion = [regex]::Match($deps, 'runtimepack\.Microsoft\.NETCore\.App\.Runtime\.win-x64/([0-9][^"]*)').Groups[1].Value
$nugetRoot = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
$runtimePack = Join-Path $nugetRoot "microsoft.netcore.app.runtime.win-x64\$runtimeVersion"
if (-not $runtimeVersion -or -not (Test-Path -LiteralPath (Join-Path $runtimePack 'THIRD-PARTY-NOTICES.TXT'))) {
    throw "Could not find the .NET runtime pack notices for version '$runtimeVersion' under $nugetRoot."
}
Copy-Item -LiteralPath (Join-Path $projectRoot 'licenses') -Destination $stageRoot -Recurse
Copy-Item -LiteralPath (Join-Path $runtimePack 'LICENSE.TXT') -Destination (Join-Path $stageRoot 'licenses\dotnet-LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $runtimePack 'THIRD-PARTY-NOTICES.TXT') -Destination (Join-Path $stageRoot 'licenses\dotnet-THIRD-PARTY-NOTICES.txt')

New-Item -ItemType Directory -Path (Join-Path $stageRoot 'src\ffxi_texture_lab') -Force | Out-Null
$releasePythonManifestPath = Join-Path $projectRoot 'config\release_python_modules.json'
$releasePythonManifest = Get-Content -LiteralPath $releasePythonManifestPath -Raw | ConvertFrom-Json
if ($releasePythonManifest.schemaVersion -ne 1 -or $releasePythonManifest.modules.Count -eq 0) {
    throw "The release Python module manifest is missing or unsupported: $releasePythonManifestPath"
}
$runtimePythonModules = @($releasePythonManifest.modules | ForEach-Object { [string]$_ })
if (($runtimePythonModules | Sort-Object -Unique).Count -ne $runtimePythonModules.Count) {
    throw 'The release Python module manifest contains duplicate module names.'
}
foreach ($moduleName in $runtimePythonModules) {
    if ($moduleName -notmatch '^[A-Za-z_][A-Za-z0-9_]*\.py$') {
        throw "The release Python module manifest contains an unsafe module name: $moduleName"
    }
    $moduleSource = Join-Path $projectRoot "src\ffxi_texture_lab\$moduleName"
    if (-not (Test-Path -LiteralPath $moduleSource -PathType Leaf)) {
        throw "The release Python module manifest names a missing source file: $moduleSource"
    }
    Copy-Item -LiteralPath $moduleSource -Destination (Join-Path $stageRoot 'src\ffxi_texture_lab')
}
Copy-Item -LiteralPath (Join-Path $projectRoot 'pyproject.toml') -Destination $stageRoot
Copy-Item -LiteralPath (Join-Path $projectRoot 'LICENSE') -Destination $stageRoot
Copy-Item -LiteralPath (Join-Path $projectRoot 'THIRD_PARTY_NOTICES.md') -Destination $stageRoot
Copy-Item -LiteralPath (Join-Path $projectRoot 'requirements-runtime.txt') -Destination (Join-Path $stageRoot 'requirements.txt')
Copy-Item -LiteralPath (Join-Path $projectRoot 'config\texture_policy_profiles.json') -Destination (Join-Path $stageRoot 'config')
Copy-Item -LiteralPath (Join-Path $projectRoot 'config\custom_model_samples.json') -Destination (Join-Path $stageRoot 'config')
Copy-Item -LiteralPath (Join-Path $projectRoot 'config\collection_definitions.json') -Destination (Join-Path $stageRoot 'config')
Copy-Item -LiteralPath (Join-Path $projectRoot 'config\dat_identities.json') -Destination (Join-Path $stageRoot 'config')
Copy-Item -LiteralPath (Join-Path $projectRoot 'config\catalog_identity_index.json') -Destination (Join-Path $stageRoot 'config')
Copy-Item -LiteralPath (Join-Path $projectRoot 'config\ui_map_dat_exclusions.json') -Destination (Join-Path $stageRoot 'config')
Copy-Item -LiteralPath (Join-Path $projectRoot 'scripts\setup.ps1') -Destination (Join-Path $stageRoot 'scripts')
Copy-Item -LiteralPath (Join-Path $projectRoot 'scripts\PackagedEnvironment.cs') -Destination (Join-Path $stageRoot 'scripts')
Copy-Item -LiteralPath (Join-Path $projectRoot 'scripts\install-user-release.ps1') -Destination (Join-Path $stageRoot 'scripts')
Copy-Item -LiteralPath (Join-Path $projectRoot 'scripts\install-user-release.cmd') -Destination (Join-Path $stageRoot 'Install FFXI Texture Foundry.cmd')
Copy-Item -LiteralPath (Join-Path $projectRoot 'models\README.md') -Destination (Join-Path $stageRoot 'models')
foreach ($notice in @('MODEL_NOTICES.md', 'HDCUBE3_LICENSE.txt')) {
    Copy-Item -LiteralPath (Join-Path $projectRoot "models\$notice") -Destination (Join-Path $stageRoot 'models')
}
Copy-Item -LiteralPath (Join-Path $projectRoot 'models\PBRFUSION4_NOTICE.md') -Destination (Join-Path $stageRoot 'models')
# The three Default Model weights are the CUDA production assets. The NCNN/Vulkan runtime is
# developer/source-tree capability only and is not part of the 1.0 package.
Copy-Item -LiteralPath (Join-Path $projectRoot 'requirements-advanced.txt') -Destination $stageRoot
# PyTorch per build: setup installs one of these, chosen from the graphics card it finds.
Copy-Item -LiteralPath (Join-Path $projectRoot 'requirements-cuda.txt') -Destination $stageRoot
Copy-Item -LiteralPath (Join-Path $projectRoot 'requirements-directml.txt') -Destination $stageRoot
Copy-Item -LiteralPath (Join-Path $projectRoot 'scripts\setup-runtime.ps1') -Destination (Join-Path $stageRoot 'scripts')
$assets = @('models\pbrify\4x-PBRify_UpscalerV4.safetensors',
    'models\character-upscaler-detour\4xHDcube3_500k.pth',
    'models\character-upscaler-detour\4xTextureDAT2_otf.safetensors','tools\texconv.exe')
foreach ($relative in $assets) {
    $destination = Join-Path $stageRoot $relative
    New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $projectRoot $relative) -Destination $destination
}
# The official NuGet layout includes pip, venv, and all upstream license notices.
# Only the small base runtime is bundled; dependencies are still installed locally.
$pythonUrl = 'https://api.nuget.org/v3-flatcontainer/python/3.13.14/python.3.13.14.nupkg'
$pythonHash = '9ac15cfa6cab1115c83d48f2af55c554efa4d1bb044bbc4ab1c9d17ad426e16c'
$pythonCache = Join-Path $projectRoot 'work\release-runtime-cache'
$pythonArchive = Join-Path $pythonCache 'python.3.13.14.nupkg'
New-Item -ItemType Directory -Path $pythonCache -Force | Out-Null
if (-not (Test-Path -LiteralPath $pythonArchive -PathType Leaf)) {
    $pythonDownload = "$pythonArchive.download"
    Invoke-WebRequest -Uri $pythonUrl -OutFile $pythonDownload -UseBasicParsing
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $pythonDownload).Hash.ToLowerInvariant() -ne $pythonHash) {
        throw 'Private Python download SHA-256 verification failed.'
    }
    Move-Item -LiteralPath $pythonDownload -Destination $pythonArchive -Force
}
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $pythonArchive).Hash.ToLowerInvariant() -ne $pythonHash) {
    throw "Private Python cache SHA-256 verification failed: $pythonArchive"
}
$pythonRoot = Join-Path $stageRoot 'runtime\python'
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::ExtractToDirectory($pythonArchive, $pythonRoot)
$privatePython = Join-Path $pythonRoot 'tools\python.exe'
& $privatePython -I -B -c "import sys, struct, sysconfig, pip, venv; assert sys.version_info[:3] == (3, 13, 14); assert struct.calcsize('P') == 8; assert sys.implementation.name == 'cpython'; assert not sysconfig.get_config_var('Py_GIL_DISABLED')"
if ($LASTEXITCODE -ne 0) {
    throw 'The bundled private CPython runtime failed version/architecture/pip/venv validation.'
}
if (-not (Test-Path -LiteralPath (Join-Path $pythonRoot 'tools\LICENSE.txt') -PathType Leaf)) {
    throw 'The bundled Python license is missing.'
}
$pythonProvenance = [ordered]@{
    package = 'python'
    version = '3.13.14'
    architecture = 'x64'
    freeThreaded = $false
    source = $pythonUrl
    sha256 = $pythonHash
    executable = 'runtime/python/tools/python.exe'
    license = 'runtime/python/tools/LICENSE.txt'
}
$pythonProvenance | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $pythonRoot 'provenance.json') -Encoding utf8

$manifest = [ordered]@{
    schemaVersion = 1
    runtimeArchitecture = 2
    defaultProcessing = 'auto'  # the build setup installs: CUDA for NVIDIA, DirectML for other cards
    product = 'FFXI Texture Foundry'
    version = $Version
    runtime = 'win-x64-self-contained'
    releaseChannel = 'FFXI-restoration'
    creativeEnhancementEnabled = $false
    createdAtUtc = [DateTimeOffset]::UtcNow.ToString('O')
}
$manifest | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $stageRoot 'texturelab.runtime.json') -Encoding utf8

# Application wheels are downloaded/built only at packaging time. The pinned CUDA stack is
# downloaded by the installer from PyTorch's index; it is deliberately not bundled here.
$wheelRoot = Join-Path $stageRoot 'runtime\wheels'
New-Item -ItemType Directory -Path $wheelRoot -Force | Out-Null
$buildPython = Join-Path $projectRoot '.venv\Scripts\python.exe'
& $buildPython -m pip download --only-binary=:all: --dest $wheelRoot --requirement (Join-Path $stageRoot 'requirements.txt')
if ($LASTEXITCODE -ne 0) { throw 'Standard wheel download failed.' }
& $buildPython -m pip wheel --no-deps --no-build-isolation --wheel-dir $wheelRoot $stageRoot
if ($LASTEXITCODE -ne 0) { throw 'Application wheel build failed.' }
# setuptools build intermediates are generated inside this new staging directory only.
foreach ($relative in @('build','src\ffxi_texture_lab.egg-info')) {
    $generated = [IO.Path]::GetFullPath((Join-Path $stageRoot $relative))
    if (-not $generated.StartsWith($stageRoot + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe generated path.' }
    if (Test-Path -LiteralPath $generated) { Remove-Item -LiteralPath $generated -Recurse -Force }
}
$startHere = @"
FFXI TEXTURE FOUNDRY

1. Extract the entire folder to a permanent location such as C:\Games (path at most 100 characters). Don't use
   Program Files: Windows doesn't let apps save files there.
2. Use Windows x64 with a graphics card and a current driver: NVIDIA (driver 580 or newer), or AMD as a preview
   (including the graphics built into AMD processors, which work but are slow). Setup needs about 10 GB free on
   the C: drive for NVIDIA cards, less for others.
3. Connect to the Internet, then double-click "Install FFXI Texture Foundry.cmd".
   Setup finds your graphics card, downloads the pinned runtime for it (about 3 GB for NVIDIA/CUDA; less for
   other cards, which use DirectML and convert the built-in models on this PC), and validates it.
   The app isn't code-signed, so Windows may warn you first: on "Windows protected your PC" click
   More info, then Run anyway; on "Open File - Security Warning" click Run.
4. Open the desktop shortcut, add your FFXI folder, then follow Select, Detail and Enhance.

Python, the application runtime, Default Models and texture tools are included. No separate Python,
PyTorch, CUDA toolkit or .NET installation is needed. Original game files are never modified.
Keep this extracted folder. Your Library and enhanced textures are durable application data.
Python packages live in an owned, protected .tf- folder under Windows Public and require this release folder.

NVIDIA cards run the models on CUDA (RTX 20 / GTX 16 and newer; older NVIDIA cards use DirectML). Other cards
run them through DirectML (AMD preview): the same results to
within a few colour levels, but large textures need several times more video memory, so a few stay original.
Models is available after installation for importing and assigning compatible Custom Models.
Normal maps (experimental) are optional: turning them on downloads the model once (4.3 GB for NVIDIA, 1.9 GB
for other cards; see models\PBRFUSION4_NOTICE.md).
If setup reports a problem, fix it and run "Install FFXI Texture Foundry.cmd" again; it repairs its own runtime
folder, downloads missing or damaged models again, and never touches your Library or generated textures.

UPDATING: your Library lives in the folder you installed into, so don't start a new one. Close Texture Foundry,
copy everything inside this folder into your existing one (choose Replace), then run
"Install FFXI Texture Foundry.cmd" there again. It downloads the big runtime again only when that changed.

Texture Foundry is free software under the GNU GPL v3 (LICENSE). Third-party licences: THIRD_PARTY_NOTICES.md.
"@
Set-Content -LiteralPath (Join-Path $stageRoot 'START HERE.txt') -Value $startHere -Encoding utf8

$required = @(
    'app\FFXI Texture Foundry.exe',
    'src\ffxi_texture_lab\app_worker.py',
    'src\ffxi_texture_lab\catalog_bootstrap.py',
    'config\texture_policy_profiles.json',
    'config\collection_definitions.json',
    'config\dat_identities.json',
    'config\catalog_identity_index.json',
    'config\ui_map_dat_exclusions.json',
    'scripts\setup.ps1',
    'scripts\PackagedEnvironment.cs',
    'scripts\install-user-release.ps1',
    'Install FFXI Texture Foundry.cmd',
    'texturelab.runtime.json',
    'requirements.txt',
    'pyproject.toml',
    'LICENSE',
    'THIRD_PARTY_NOTICES.md',
    'licenses\Apache-2.0.txt',
    'licenses\dotnet-LICENSE.txt',
    'licenses\dotnet-THIRD-PARTY-NOTICES.txt',
    'START HERE.txt',
    'runtime\python\tools\python.exe',
    'runtime\python\tools\python313.dll',
    'runtime\python\tools\LICENSE.txt',
    'runtime\python\provenance.json',
    'runtime\wheels',
    'scripts\setup-runtime.ps1',
    'requirements-advanced.txt',
    'requirements-cuda.txt',
    'requirements-directml.txt',
    'models\pbrify\4x-PBRify_UpscalerV4.safetensors',
    'models\character-upscaler-detour\4xHDcube3_500k.pth',
    'models\character-upscaler-detour\4xTextureDAT2_otf.safetensors',
    'tools\texconv.exe',
    'models\MODEL_NOTICES.md',
    'models\HDCUBE3_LICENSE.txt',
    'models\PBRFUSION4_NOTICE.md'
)
foreach ($relative in $required) {
    if (-not (Test-Path -LiteralPath (Join-Path $stageRoot $relative))) {
        throw "Release staging verification failed; missing $relative"
    }
}
# Removed runtime plumbing must not reappear: the optional component and the NCNN/Vulkan runtime.
foreach ($forbidden in @('PROJECT_CONTEXT.md', '.venv', 'work', 'tests', 'scripts\advanced-model-support.ps1',
    'tools\ncnn', 'models\ncnn', 'config\ncnn_models.json', 'config\ncnn_runtime.json')) {
    if (Test-Path -LiteralPath (Join-Path $stageRoot $forbidden)) {
        throw "Release staging verification failed; forbidden development content present: $forbidden"
    }
}
# DirectML graphs are converted on each PC at setup; a converted model is never redistributed (HDCube3's licence).
$converted = @(Get-ChildItem -LiteralPath (Join-Path $stageRoot 'models') -Recurse -File -Filter '*.onnx*')
if ($converted) { throw "Release staging verification failed; converted model graphs must not ship: $($converted.Name -join ', ')" }
$packagedPythonModules = @(Get-ChildItem -LiteralPath (Join-Path $stageRoot 'src\ffxi_texture_lab') -File -Filter '*.py' |
    Select-Object -ExpandProperty Name |
    Sort-Object)
$expectedPythonModules = @($runtimePythonModules | Sort-Object)
if (Compare-Object -ReferenceObject $expectedPythonModules -DifferenceObject $packagedPythonModules) {
    throw 'Release staging verification failed; packaged Python modules do not match the supported runtime manifest.'
}
# Compare every runtime file to the hash-verified upstream archive, including notices.
$upstreamPython = [IO.Compression.ZipFile]::OpenRead($pythonArchive)
try {
    foreach ($entry in $upstreamPython.Entries) {
        if ([string]::IsNullOrEmpty($entry.Name)) { continue }
        $stream = $entry.Open()
        $sha = [Security.Cryptography.SHA256]::Create()
        try {
            $expectedHash = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '').ToLowerInvariant()
        }
        finally { $stream.Dispose(); $sha.Dispose() }
        $bundledFile = Join-Path $pythonRoot $entry.FullName
        if ((Get-FileHash -Algorithm SHA256 -LiteralPath $bundledFile).Hash.ToLowerInvariant() -ne $expectedHash) {
            throw "Bundled Python content verification failed: $($entry.FullName)"
        }
    }
}
finally { $upstreamPython.Dispose() }
# Keep the installer's 100-character release-root budget tied to the package.
foreach ($file in Get-ChildItem -LiteralPath $stageRoot -File -Recurse) {
    $relative = $file.FullName.Substring($stageRoot.Length + 1)
    $directory = Split-Path -Parent $relative
    if ($relative.Length -gt 125 -or $directory.Length -gt 100) {
        throw "Packaged path exceeds the setup path contract: $relative"
    }
    if ($file.Extension -eq '.py') {
        $bytecode = Join-Path $directory ("__pycache__\" + $file.BaseName + '.cpython-313.opt-2.pyc')
        if ($bytecode.Length -gt 125) { throw "Generated Python path exceeds the setup path contract: $bytecode" }
    }
}
$packagedInstaller = Get-Content -LiteralPath (Join-Path $stageRoot 'scripts\install-user-release.ps1') -Raw
if (-not $packagedInstaller.Contains("BasePython = (Join-Path `$projectRoot 'runtime\python\tools\python.exe')") -or
    $startHere.Contains('Install 64-bit Python')) {
    throw 'Packaged installer/instructions do not use the included Python runtime.'
}

Compress-Archive -LiteralPath $stageRoot -DestinationPath $zipPath -CompressionLevel Optimal
if (-not (Test-Path -LiteralPath $zipPath -PathType Leaf)) {
    throw 'Release archive was not created.'
}

Write-Host 'User release created and structurally verified.'
Write-Host "Folder: $stageRoot"
Write-Host "Archive: $zipPath"
