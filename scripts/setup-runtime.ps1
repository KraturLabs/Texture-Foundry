[CmdletBinding()]
param([switch]$Check, [switch]$Force, [string]$GameRoot, [ValidateSet('auto', 'cuda', 'directml')][string]$Flavor = 'auto')
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$releaseRoot = Split-Path -Parent $PSScriptRoot
[Environment]::CurrentDirectory = $releaseRoot
Set-Location -LiteralPath $releaseRoot
if (-not (Test-Path -LiteralPath (Join-Path $releaseRoot 'texturelab.runtime.json'))) { throw 'Use this command in an extracted release.' }
if (-not ('FFXITextureLab.Core.PackagedEnvironment' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'PackagedEnvironment.cs') }
$runtime = New-Object FFXITextureLab.Core.PackagedEnvironment($releaseRoot)
$saved = @{}
foreach ($entry in Get-ChildItem Env: | Where-Object { $_.Name -like 'PYTHON*' -or $_.Name -in @('TEMP','TMP','FFXI_TEXTURE_FOUNDRY_GPU_BACKEND') }) { $saved[$entry.Name] = $entry.Value }
function Assert-Exit([string]$Phase) { if ($LASTEXITCODE -ne 0) { throw "$Phase failed with exit code $LASTEXITCODE." } }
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
        $adapters = @(Get-CimInstance Win32_VideoController | ForEach-Object Name | Where-Object { $_ })
        if ($Flavor -eq 'auto') {
            if ($adapters | Where-Object { $_ -match 'NVIDIA' }) {
                try { $capabilities = @(& nvidia-smi --query-gpu=compute_cap --format=csv,noheader 2>$null | ForEach-Object { [double]$_ }) } catch { $capabilities = @() }
                if ($capabilities.Count -and -not ($capabilities | Where-Object { $_ -ge 7.5 })) {
                    Write-Host 'This NVIDIA card is older than the CUDA build supports (RTX 20 / GTX 16 and newer).'
                    $Flavor = 'directml'
                }
                else { $Flavor = 'cuda' }
            }
            elseif ($adapters | Where-Object { $_ -notmatch 'Microsoft Basic|Virtual|Remote' }) { $Flavor = 'directml' }
            else { throw "Texture Foundry needs a graphics card. Detected: $($adapters -join ', '). No packages were installed." }
        }
        if ($Flavor -eq 'cuda') { Write-Host 'Setting up for an NVIDIA graphics card (CUDA).' }
        else { Write-Host 'Setting up for DirectML (AMD and other graphics cards).' }
        # A live worker may hold DLLs or still need assets. Do not alter its environment.
        foreach ($process in Get-CimInstance Win32_Process) {
            if ($process.ExecutablePath -and ($process.ExecutablePath.StartsWith($runtime.Root + '\', [StringComparison]::OrdinalIgnoreCase) -or $process.ExecutablePath.StartsWith((Join-Path $releaseRoot 'app') + '\', [StringComparison]::OrdinalIgnoreCase))) { throw 'Close this Texture Foundry installation before changing its runtime.' }
        }
        $runtime.BeginSetup()
        $runtime.Deactivate()
        $runtime.ResetIncomplete()
        $runtime.PrepareTemp()
        $env:TEMP = $runtime.Temp; $env:TMP = $runtime.Temp
        $base = Join-Path $releaseRoot 'runtime\python\tools\python.exe'
        & $base -I -m venv $runtime.Root
        Assert-Exit 'Private runtime creation'
        $python = $runtime.Python
        & $python -m pip install --no-index --find-links (Join-Path $releaseRoot 'runtime\wheels') --requirement (Join-Path $releaseRoot 'requirements.txt') 'ffxi-texture-lab==1.1.5'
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
    if (-not $Check) { $runtime.Activate() }
    Write-Host "Texture Foundry runtime is ready: $python"
    $global:LASTEXITCODE = 0
}
finally {
    if (-not $Check) { $runtime.CleanTemp() }
    $runtime.Dispose()
    foreach ($entry in Get-ChildItem Env: | Where-Object { $_.Name -like 'PYTHON*' -or $_.Name -in @('TEMP','TMP','FFXI_TEXTURE_FOUNDRY_GPU_BACKEND') }) { [Environment]::SetEnvironmentVariable($entry.Name, $null, 'Process') }
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name], 'Process') }
}
