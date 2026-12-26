[CmdletBinding()]
param([switch]$Check, [switch]$Force, [string]$GameRoot, [ValidateSet('auto', 'cuda', 'directml')][string]$Flavor = 'auto')
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$releaseRoot = Split-Path -Parent $PSScriptRoot
[Environment]::CurrentDirectory = $releaseRoot
Set-Location -LiteralPath $releaseRoot
if (-not (Test-Path -LiteralPath (Join-Path $releaseRoot 'texturelab.runtime.json'))) { throw 'Use this command in an extracted release.' }
if (-not ('FFXITextureLab.Core.PackagedEnvironment' -as [type])) { Add-Type -LiteralPath (Join-Path $PSScriptRoot 'PackagedEnvironment.cs') }
$application = 'ffxi-texture-lab==1.1.10'
$base = Join-Path $releaseRoot 'runtime\python\tools\python.exe'
$copyAgain = 'Extract the Texture Foundry zip again, copy everything in it into this folder (choose Replace), then run "Install FFXI Texture Foundry.cmd" again. Your Library and enhanced textures are safe.'
foreach ($relative in @('requirements.txt', 'requirements-advanced.txt', 'requirements-cuda.txt', 'requirements-directml.txt', 'runtime\python\provenance.json', 'runtime\python\tools\python.exe')) {
    if (-not (Test-Path -LiteralPath (Join-Path $releaseRoot $relative) -PathType Leaf)) { throw "A Texture Foundry file is missing: $relative. $copyAgain" }
}
$runtime = New-Object FFXITextureLab.Core.PackagedEnvironment($releaseRoot)
$saved = @{}
foreach ($entry in Get-ChildItem Env: | Where-Object { $_.Name -like 'PYTHON*' -or $_.Name -in @('TEMP','TMP','FFXI_TEXTURE_FOUNDRY_GPU_BACKEND') }) { $saved[$entry.Name] = $entry.Value }
function Assert-Exit([string]$Phase) { if ($LASTEXITCODE -ne 0) { throw "$Phase failed with exit code $LASTEXITCODE." } }
function Test-Runtime([string]$Python) {
    # Healthy: the wanted build's exact pins, no package file missing or cut short, and PyTorch loads.
    $ErrorActionPreference = 'Continue'  # Windows PowerShell turns a native program's stderr into an error under Stop
    & $Python -m pip check *> $null
    if ($LASTEXITCODE -ne 0) { return $false }
    & $Python -c "from importlib.metadata import distributions, version; from pathlib import Path; import sys; pins=[l for a in sys.argv[1:] for l in Path(a).read_text().splitlines()]; assert all(version(p.split('==')[0])==p.split('==')[1] for p in pins if p and not p.startswith('#')); assert all(f.size is None or f.locate().stat().st_size==f.size for d in distributions() if d.name!='ffxi-texture-lab' for f in d.files or []); import torch, torchvision" (Join-Path $releaseRoot 'requirements.txt') (Join-Path $releaseRoot 'requirements-advanced.txt') (Join-Path $releaseRoot "requirements-$Flavor.txt") *> $null
    return $LASTEXITCODE -eq 0
}
try {
    foreach ($entry in Get-ChildItem Env: | Where-Object { $_.Name -like 'PYTHON*' }) { [Environment]::SetEnvironmentVariable($entry.Name, $null, 'Process') }
    $env:PYTHONNOUSERSITE = '1'
    $env:PYTHONPATH = Join-Path $releaseRoot 'src'
    # The installed build decides the engine (CUDA PyTorch for NVIDIA, DirectML otherwise); the final
    # environment check below is authoritative.
    if ($Check) {
        $python = [FFXITextureLab.Core.PackagedEnvironment]::ResolvePython($releaseRoot)
        $Flavor = (& $python -c "from importlib.metadata import version; print('cuda' if '+cu' in version('torch') else 'directml')")
        Assert-Exit 'Installed build detection'
    }
    else {
        # Choose the build from the cards Windows reports, before any download: an NVIDIA card gets CUDA (as in
        # 1.0); any other real card (AMD, Intel, the graphics in a processor) gets DirectML. The pinned CUDA
        # PyTorch (cu130) runs compute capability 7.5 and newer only (RTX 20 / GTX 16 onward), so older NVIDIA
        # cards (GTX 900/1000, Titan V) get DirectML too. No answer from nvidia-smi keeps CUDA.
        try { $nvidia = @(& nvidia-smi --query-gpu=compute_cap,driver_version --format=csv,noheader 2>$null | ForEach-Object { $row = $_ -split ','; [pscustomobject]@{ Capability = [double]$row[0]; Driver = $row[1].Trim(); Branch = [int]($row[1].Trim() -split '\.')[0] } }) } catch { $nvidia = @() }
        # A driver too old to know compute_cap rejects the whole question; its version alone still tells.
        if (-not $nvidia.Count) { try { $nvidia = @(& nvidia-smi --query-gpu=driver_version --format=csv,noheader 2>$null | ForEach-Object { [pscustomobject]@{ Capability = 7.5; Driver = "$_".Trim(); Branch = [int]("$_".Trim() -split '\.')[0] } }) } catch { $nvidia = @() } }
        $adapters = @(Get-CimInstance Win32_VideoController | ForEach-Object Name | Where-Object { $_ })
        if ($Flavor -eq 'auto') {
            if ($adapters | Where-Object { $_ -match 'NVIDIA' }) {
                if ($nvidia.Count -and -not ($nvidia | Where-Object { $_.Capability -ge 7.5 })) {
                    Write-Host 'This NVIDIA card is older than the CUDA build supports (RTX 20 / GTX 16 and newer).'
                    $Flavor = 'directml'
                }
                else { $Flavor = 'cuda' }
            }
            elseif ($adapters | Where-Object { $_ -notmatch 'Microsoft Basic|Virtual|Remote' }) { $Flavor = 'directml' }
            else { throw "Texture Foundry needs a graphics card. Detected: $($adapters -join ', '). No packages were installed." }
        }
        # CUDA 13.x needs driver 580 or newer (NVIDIA's CUDA Toolkit 13.0 release notes).
        if ($Flavor -eq 'cuda' -and $nvidia.Count -and $nvidia[0].Branch -lt 580) {
            throw "Your NVIDIA driver ($($nvidia[0].Driver)) is too old for Texture Foundry. Update your NVIDIA driver to version 580 or newer from https://www.nvidia.com/drivers, restart the PC, then run the installer again. Nothing was downloaded or changed."
        }
        if ($Flavor -eq 'cuda') { Write-Host 'Setting up for an NVIDIA graphics card (CUDA).' }
        else { Write-Host 'Setting up for DirectML (AMD and other graphics cards).' }
        # A live worker may hold DLLs or still need assets. Do not alter its environment.
        foreach ($process in Get-CimInstance Win32_Process) {
            if ($process.ExecutablePath -and ($process.ExecutablePath.StartsWith($runtime.Root + '\', [StringComparison]::OrdinalIgnoreCase) -or $process.ExecutablePath.StartsWith((Join-Path $releaseRoot 'app') + '\', [StringComparison]::OrdinalIgnoreCase))) { throw 'Close this Texture Foundry installation before changing its runtime.' }
        }
        # Files first, so a problem with them leaves the installed runtime alone.
        if (-not (Get-ChildItem -LiteralPath (Join-Path $releaseRoot 'runtime\wheels') -Filter ($application.Replace('-', '_').Replace('==', '-') + '-*.whl') -ErrorAction SilentlyContinue)) { throw "Texture Foundry's own package is missing from runtime\wheels. $copyAgain" }
        foreach ($part in @('production', 'texconv')) {
            & $base -B -m ffxi_texture_lab.download_models --only $part
            if ($LASTEXITCODE -ne 0) { throw "A model or tool file is missing or damaged and could not be downloaded. Check the Internet connection and run the installer again, or: $copyAgain" }
        }
        # An update usually changes only the application: keep a healthy runtime instead of downloading it again.
        $keep = $false
        if (-not $Force) {
            try { $keep = Test-Runtime ([FFXITextureLab.Core.PackagedEnvironment]::ResolvePython($releaseRoot)) } catch { $keep = $false }
        }
        $runtime.BeginSetup()
        $runtime.PrepareTemp()
        $env:TEMP = $runtime.Temp; $env:TMP = $runtime.Temp
        $python = $runtime.Python
        if ($keep) {
            Write-Host 'The installed runtime is healthy; updating only the application.'
            & $python -m pip install --no-index --no-deps --force-reinstall --find-links (Join-Path $releaseRoot 'runtime\wheels') $application
            $keep = $LASTEXITCODE -eq 0
        }
        if (-not $keep) {
            $runtime.Deactivate()
            $runtime.ResetIncomplete()
            $runtime.PrepareTemp()
            & $base -I -m venv $runtime.Root
            Assert-Exit 'Private runtime creation'
            & $python -m pip install --no-index --find-links (Join-Path $releaseRoot 'runtime\wheels') --requirement (Join-Path $releaseRoot 'requirements.txt') $application
            Assert-Exit 'Application runtime installation'
            if ($Flavor -eq 'cuda') {
                # The pinned CUDA stack comes from PyTorch's own index and needs Internet access.
                & $python -m pip install --no-deps --requirement (Join-Path $releaseRoot 'requirements-cuda.txt') --index-url https://download.pytorch.org/whl/cu130
                Assert-Exit 'CUDA PyTorch installation'
            }
            else {
                & $python -m pip install --no-deps --requirement (Join-Path $releaseRoot 'requirements-directml.txt')
                Assert-Exit 'DirectML model tools installation'
            }
            & $python -m pip install --requirement (Join-Path $releaseRoot 'requirements-advanced.txt')
            Assert-Exit 'Model runtime installation'
        }
    }
    & $python -m pip check
    Assert-Exit 'Dependency validation'
    & $python -c "from importlib.metadata import version; from pathlib import Path; import sys; pins=[l for a in sys.argv[1:] for l in Path(a).read_text().splitlines()]; assert all(version(p.split('==')[0])==p.split('==')[1] for p in pins if p and not p.startswith('#'))" (Join-Path $releaseRoot 'requirements-advanced.txt') (Join-Path $releaseRoot "requirements-$Flavor.txt")
    Assert-Exit 'Model runtime version validation'
    if ($Flavor -eq 'directml' -and -not $Check) {
        # DirectML runs ONNX graphs. They are converted here from the shipped original models (HDCube3's licence
        # allows adapting your own copy, not redistributing a converted one), and each is checked against the
        # original before it is kept.
        & $python -m ffxi_texture_lab.onnx_export --built-ins
        Assert-Exit 'DirectML model conversion'
    }
    $arguments = @('-m','ffxi_texture_lab.environment_check','--self-contained-app')
    if ($GameRoot) { $arguments += @('--game-root', $GameRoot) }
    & $python @arguments
    Assert-Exit 'Runtime, graphics card and Default Model validation'
    if (-not $Check) {
        if (-not $keep) { $runtime.Activate() }
        try { $problems = $runtime.RemoveStale() } catch { $problems = @("$_") }
        foreach ($problem in $problems) { Write-Warning "An old Texture Foundry runtime could not be removed: $problem" -WarningAction Continue }
    }
    Write-Host "Texture Foundry runtime is ready: $python"
    $global:LASTEXITCODE = 0
}
finally {
    try { if (-not $Check) { $runtime.CleanTemp() } }
    catch { Write-Warning "Setup's temporary files could not be removed: $_" -WarningAction Continue }
    $runtime.Dispose()
    foreach ($entry in Get-ChildItem Env: | Where-Object { $_.Name -like 'PYTHON*' -or $_.Name -in @('TEMP','TMP','FFXI_TEXTURE_FOUNDRY_GPU_BACKEND') }) { [Environment]::SetEnvironmentVariable($entry.Name, $null, 'Process') }
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name], 'Process') }
}
