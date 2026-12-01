[CmdletBinding()]
param([switch]$Check, [switch]$Force, [string]$GameRoot)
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
    # Texture Foundry 1.0 requires NVIDIA/CUDA. The final environment check below is authoritative.
    $env:FFXI_TEXTURE_FOUNDRY_GPU_BACKEND = 'cuda'
    if ($Check) { $python = [FFXITextureLab.Core.PackagedEnvironment]::ResolvePython($releaseRoot) }
    else {
        # Fail before the multi-GB CUDA download when Windows reports no NVIDIA display adapter.
        $adapters = @(Get-CimInstance Win32_VideoController | ForEach-Object Name)
        if (-not ($adapters | Where-Object { $_ -match 'NVIDIA' })) {
            throw "Texture Foundry requires an NVIDIA graphics card with a current driver. Detected: $(($adapters | Where-Object { $_ }) -join ', '). No packages were installed."
        }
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
        & $python -m pip install --no-index --find-links (Join-Path $releaseRoot 'runtime\wheels') --requirement (Join-Path $releaseRoot 'requirements.txt') 'ffxi-texture-lab==1.0.0'
        Assert-Exit 'Application runtime installation'
        # The pinned CUDA stack comes from PyTorch's own index and needs Internet access.
        & $python -m pip install --no-deps 'torch==2.13.0+cu130' 'torchvision==0.28.0+cu130' --index-url https://download.pytorch.org/whl/cu130
        Assert-Exit 'CUDA PyTorch installation'
        & $python -m pip install --requirement (Join-Path $releaseRoot 'requirements-advanced.txt')
        Assert-Exit 'CUDA model runtime installation'
    }
    & $python -m pip check
    Assert-Exit 'Dependency validation'
    & $python -c "from importlib.metadata import version; from pathlib import Path; import sys; pins=Path(sys.argv[1]).read_text().splitlines(); assert all(version(p.split('==')[0])==p.split('==')[1] for p in pins if p and not p.startswith('#'))" (Join-Path $releaseRoot 'requirements-advanced.txt')
    Assert-Exit 'CUDA runtime version validation'
    $arguments = @('-m','ffxi_texture_lab.environment_check','--self-contained-app')
    if ($GameRoot) { $arguments += @('--game-root', $GameRoot) }
    & $python @arguments
    Assert-Exit 'Runtime, CUDA and Default Model validation'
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
