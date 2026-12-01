[CmdletBinding()]
param(
    [ValidateSet('none', 'current', 'all')]
    [string]$Models = 'none',

    [switch]$DownloadTexconv,

    [switch]$Check,

    [switch]$Force,

    [string]$GameRoot,

    [switch]$SelfContainedApp,

    [switch]$BootstrapOnly,

    [string]$BasePython
)

$ErrorActionPreference = 'Stop'
# Required native commands are checked explicitly on both PowerShell 5.1 and 7.
$PSNativeCommandUseErrorActionPreference = $false

$projectRoot = Split-Path -Parent $PSScriptRoot
$venvRoot = Join-Path $projectRoot '.venv'
$venvPython = Join-Path $projectRoot '.venv\Scripts\python.exe'
$environmentCheck = Join-Path $projectRoot 'src\ffxi_texture_lab\environment_check.py'
$packaged = Test-Path -LiteralPath (Join-Path $projectRoot 'texturelab.runtime.json') -PathType Leaf
if ($packaged -and (Get-Content -LiteralPath (Join-Path $projectRoot 'texturelab.runtime.json') -Raw | ConvertFrom-Json).runtimeArchitecture -eq 2) {
    & (Join-Path $PSScriptRoot 'setup-runtime.ps1') -Check:$Check -Force:$Force -GameRoot $GameRoot
    exit $LASTEXITCODE
}
$packagedEnvironment = $null
$savedTemp = $env:TEMP
$savedTmp = $env:TMP

function Assert-NativeSuccess {
    param([int]$ExitCode, [string]$Phase)
    if ($ExitCode -ne 0) { throw "$Phase failed with exit code $ExitCode." }
}

$pythonProbe = @'
import json
import os
import struct
import sys
import sysconfig

print(json.dumps({
    'executable': os.path.abspath(sys.executable),
    'prefix': os.path.abspath(sys.prefix),
    'base_prefix': os.path.abspath(sys.base_prefix),
    'version_major': sys.version_info.major,
    'version_minor': sys.version_info.minor,
    'version_micro': sys.version_info.micro,
    'bits': struct.calcsize('P') * 8,
    'implementation': sys.implementation.name,
    'free_threaded': bool(sysconfig.get_config_var('Py_GIL_DISABLED')),
}))
'@

function Invoke-PythonProbe {
    param(
        [Parameter(Mandatory = $true)][string]$Executable,
        [string[]]$PrefixArguments = @()
    )

    if (-not (Test-Path -LiteralPath $Executable -PathType Leaf)) {
        return $null
    }

    $previousNativePreference = $PSNativeCommandUseErrorActionPreference
    try {
        $PSNativeCommandUseErrorActionPreference = $false
        $isolationArguments = @()
        if (-not [string]::IsNullOrWhiteSpace($BasePython)) {
            $isolationArguments = @('-I')
        }
        $output = @(& $Executable @PrefixArguments @isolationArguments -c $pythonProbe 2>$null)
        $exitCode = $LASTEXITCODE
    }
    catch {
        return $null
    }
    finally {
        $PSNativeCommandUseErrorActionPreference = $previousNativePreference
    }

    if ($exitCode -ne 0 -or $output.Count -eq 0) {
        return $null
    }

    try {
        $probe = ($output | Select-Object -Last 1) | ConvertFrom-Json
        return [pscustomobject]@{
            executable = [string]$probe.executable
            prefix = [string]$probe.prefix
            base_prefix = [string]$probe.base_prefix
            version_major = [int]$probe.version_major
            version_minor = [int]$probe.version_minor
            version_micro = [int]$probe.version_micro
            bits = [int]$probe.bits
            implementation = [string]$probe.implementation
            free_threaded = [bool]$probe.free_threaded
        }
    }
    catch {
        return $null
    }
}

function Add-UniquePath {
    param(
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][System.Collections.Generic.List[string]]$Paths,
        [Parameter(Mandatory = $false)][string]$Path
    )

    if ([string]::IsNullOrWhiteSpace($Path)) {
        return
    }

    $candidate = $Path.Trim().Trim('"')
    if (-not [IO.Path]::IsPathRooted($candidate)) {
        return
    }
    try {
        $candidate = [IO.Path]::GetFullPath($candidate)
    }
    catch {
        return
    }

    foreach ($existing in $Paths) {
        if ([StringComparer]::OrdinalIgnoreCase.Equals($existing, $candidate)) {
            return
        }
    }
    [void]$Paths.Add($candidate)
}

function Get-EnvironmentPathEntries {
    $entries = [System.Collections.Generic.List[string]]::new()
    foreach ($scope in @('User', 'Machine')) {
        $pathValue = [Environment]::GetEnvironmentVariable('Path', $scope)
        if ([string]::IsNullOrWhiteSpace($pathValue)) {
            continue
        }
        foreach ($entry in $pathValue -split ';') {
            if (-not [string]::IsNullOrWhiteSpace($entry)) {
                [void]$entries.Add($entry.Trim().Trim('"'))
            }
        }
    }
    return $entries
}

function Get-RegistryPython313Candidates {
    $candidates = [System.Collections.Generic.List[string]]::new()
    $keys = @(
        'HKCU:\Software\Python\PythonCore\3.13\InstallPath',
        'HKLM:\Software\Python\PythonCore\3.13\InstallPath',
        'HKLM:\Software\WOW6432Node\Python\PythonCore\3.13\InstallPath'
    )

    foreach ($keyPath in $keys) {
        try {
            $key = Get-Item -LiteralPath $keyPath -ErrorAction Stop
            $executable = [string]$key.GetValue('ExecutablePath')
            if (-not [string]::IsNullOrWhiteSpace($executable)) {
                Add-UniquePath -Paths $candidates -Path $executable
            }

            $installPath = [string]$key.GetValue('')
            if (-not [string]::IsNullOrWhiteSpace($installPath)) {
                Add-UniquePath -Paths $candidates -Path (Join-Path $installPath 'python.exe')
            }
        }
        catch {
            # A missing registry view is normal; other candidates are still checked.
        }
    }
    return $candidates
}

function Get-PythonLauncherCandidates {
    $candidates = [System.Collections.Generic.List[string]]::new()
    $current = @(Get-Command py -CommandType Application -All -ErrorAction SilentlyContinue)
    foreach ($command in $current) {
        Add-UniquePath -Paths $candidates -Path $command.Source
    }

    foreach ($entry in Get-EnvironmentPathEntries) {
        Add-UniquePath -Paths $candidates -Path (Join-Path $entry 'py.exe')
    }

    $localAppData = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
    $programFiles = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)
    Add-UniquePath -Paths $candidates -Path (Join-Path $localAppData 'Programs\Python\Launcher\py.exe')
    Add-UniquePath -Paths $candidates -Path (Join-Path $programFiles 'Python Launcher\py.exe')
    return $candidates
}

function Get-PythonInterpreterCandidates {
    $candidates = [System.Collections.Generic.List[string]]::new()
    foreach ($candidate in Get-RegistryPython313Candidates) {
        Add-UniquePath -Paths $candidates -Path $candidate
    }

    $localAppData = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
    $programFiles = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)
    $programFilesX86 = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
    Add-UniquePath -Paths $candidates -Path (Join-Path $localAppData 'Programs\Python\Python313\python.exe')
    Add-UniquePath -Paths $candidates -Path (Join-Path $programFiles 'Python313\python.exe')
    if (-not [string]::IsNullOrWhiteSpace($programFilesX86)) {
        Add-UniquePath -Paths $candidates -Path (Join-Path $programFilesX86 'Python313\python.exe')
    }

    foreach ($entry in Get-EnvironmentPathEntries) {
        Add-UniquePath -Paths $candidates -Path (Join-Path $entry 'python.exe')
    }
    return $candidates
}

function Get-PythonProbeIssue {
    param(
        [Parameter(Mandatory = $false)]$Probe,
        [Parameter(Mandatory = $true)][string]$ExpectedPrefix,
        [switch]$RequireWorktree
    )

    if ($null -eq $Probe) {
        return 'could not be executed'
    }
    if ($Probe.version_major -ne 3 -or $Probe.version_minor -ne 13) {
        return "is Python $($Probe.version_major).$($Probe.version_minor), not Python 3.13"
    }
    if ($Probe.bits -ne 64) {
        return "is $($Probe.bits)-bit; 64-bit Python 3.13 is required"
    }
    if ($RequireWorktree -and
        [StringComparer]::OrdinalIgnoreCase.Equals($Probe.prefix, $Probe.base_prefix)) {
        return 'is a base interpreter, not a virtual environment'
    }
    if (-not $RequireWorktree -and
        -not [StringComparer]::OrdinalIgnoreCase.Equals($Probe.prefix, $Probe.base_prefix)) {
        return 'is a virtual environment, not a base interpreter'
    }

    $basePythonPath = Join-Path $Probe.base_prefix 'python.exe'
    if (-not (Test-Path -LiteralPath $basePythonPath -PathType Leaf)) {
        return "records a missing base interpreter: $basePythonPath"
    }

    if ($RequireWorktree -and
        -not [StringComparer]::OrdinalIgnoreCase.Equals($Probe.prefix, $ExpectedPrefix)) {
        return "has prefix $($Probe.prefix), not the checkout-local environment $ExpectedPrefix"
    }

    return $null
}

function Get-ValidatedPython313 {
    $rejections = [System.Collections.Generic.List[string]]::new()
    $launcherCandidates = [System.Collections.Generic.List[string]]::new()
    foreach ($candidate in Get-PythonLauncherCandidates) {
        Add-UniquePath -Paths $launcherCandidates -Path $candidate
    }

    $installedCandidates = [System.Collections.Generic.List[string]]::new()
    foreach ($launcherPath in $launcherCandidates) {
        $launcherProbe = Invoke-PythonProbe -Executable $launcherPath -PrefixArguments @('-3.13')
        $launcherIssue = Get-PythonProbeIssue -Probe $launcherProbe -ExpectedPrefix $projectRoot
        if ($null -eq $launcherIssue) {
            return [pscustomobject]@{
                Path = [IO.Path]::GetFullPath($launcherProbe.executable)
                Version = "$($launcherProbe.version_major).$($launcherProbe.version_minor).$($launcherProbe.version_micro)"
                Bits = $launcherProbe.bits
                Source = 'py -3.13'
            }
        }
        $rejections.Add("$launcherPath -3.13 $launcherIssue")

        $previousNativePreference = $PSNativeCommandUseErrorActionPreference
        try {
            $PSNativeCommandUseErrorActionPreference = $false
            $installed = @(& $launcherPath -0p 2>$null)
            $exitCode = $LASTEXITCODE
            if ($exitCode -ne 0) { $installed = @() }
        }
        catch {
            $installed = @()
        }
        finally {
            $PSNativeCommandUseErrorActionPreference = $previousNativePreference
        }
        foreach ($line in $installed) {
            if ($line -match '(?<candidate>[A-Za-z]:\\.*python\.exe)\s*$') {
                Add-UniquePath -Paths $installedCandidates -Path $Matches.candidate
            }
        }
    }

    foreach ($candidate in Get-PythonInterpreterCandidates) {
        Add-UniquePath -Paths $installedCandidates -Path $candidate
    }

    $ambientPython = @(Get-Command python -CommandType Application -All -ErrorAction SilentlyContinue) |
        Select-Object -First 1
    if ($null -ne $ambientPython) {
        Add-UniquePath -Paths $installedCandidates -Path $ambientPython.Source
    }

    foreach ($candidate in $installedCandidates) {
        $probe = Invoke-PythonProbe -Executable $candidate
        $issue = Get-PythonProbeIssue -Probe $probe -ExpectedPrefix $projectRoot
        if ($null -eq $issue) {
            return [pscustomobject]@{
                Path = [IO.Path]::GetFullPath($probe.executable)
                Version = "$($probe.version_major).$($probe.version_minor).$($probe.version_micro)"
                Bits = $probe.bits
                Source = 'Python launcher installation list'
            }
        }
        $rejections.Add("$candidate $issue")
    }

    $detail = if ($rejections.Count -gt 0) {
        " Candidates rejected: $($rejections -join '; ')."
    }
    else {
        ''
    }
    throw "A real 64-bit Python 3.13 installation is required to create this checkout's .venv. Install Python 3.13 with the Windows launcher so 'py -3.13' works, then rerun setup.$detail"
}

# Packaged setup owns its Python environment only for this invocation. Restore the
# caller's settings even on failure; the application worker still uses PYTHONPATH.
$savedPythonEnvironment = @{}
try {
if ($packaged) {
    if (-not ('FFXITextureLab.Core.PackagedEnvironment' -as [type])) {
        Add-Type -Path (Join-Path $PSScriptRoot 'PackagedEnvironment.cs')
    }
    $packagedEnvironment = New-Object FFXITextureLab.Core.PackagedEnvironment($projectRoot)
    $venvRoot = $packagedEnvironment.Root
    $venvPython = $packagedEnvironment.Python
    $BasePython = Join-Path $projectRoot 'runtime\python\tools\python.exe'
    if ($Check) {
        $venvPython = [FFXITextureLab.Core.PackagedEnvironment]::ResolvePython($projectRoot)
    }
    else {
        $packagedEnvironment.BeginSetup()
        $packagedEnvironment.PrepareTemp()
        $env:TEMP = $packagedEnvironment.Temp
        $env:TMP = $packagedEnvironment.Temp
    }
}
if (-not [string]::IsNullOrWhiteSpace($BasePython)) {
    foreach ($entry in @(Get-ChildItem Env: | Where-Object { $_.Name -like 'PYTHON*' })) {
        $savedPythonEnvironment[$entry.Name] = $entry.Value
        [Environment]::SetEnvironmentVariable($entry.Name, $null, 'Process')
    }
}

if (-not (Test-Path -LiteralPath $venvRoot -PathType Container) -and
    (Test-Path -LiteralPath $venvRoot)) {
    throw "The checkout's .venv path is a file, not a directory: $venvRoot"
}

if (-not [string]::IsNullOrWhiteSpace($BasePython)) {
    $explicitPythonPath = [IO.Path]::GetFullPath($BasePython)
    $explicitProbe = Invoke-PythonProbe -Executable $explicitPythonPath
    $explicitIssue = Get-PythonProbeIssue -Probe $explicitProbe -ExpectedPrefix $projectRoot
    if ($null -eq $explicitIssue -and
        ($explicitProbe.implementation -ne 'cpython' -or $explicitProbe.free_threaded)) {
        $explicitIssue = 'must be normal non-free-threaded CPython'
    }
    if ($null -eq $explicitIssue -and
        -not [StringComparer]::OrdinalIgnoreCase.Equals($explicitProbe.executable, $explicitPythonPath)) {
        $explicitIssue = 'resolved to a different interpreter'
    }
    if ($null -ne $explicitIssue) {
        throw "The supplied private Python interpreter $explicitPythonPath $explicitIssue. System Python fallback is disabled."
    }
    $selectedPython = [pscustomobject]@{
        Path = $explicitPythonPath
        Version = "$($explicitProbe.version_major).$($explicitProbe.version_minor).$($explicitProbe.version_micro)"
        Bits = $explicitProbe.bits
    }
}
else {
    $selectedPython = Get-ValidatedPython313
}
Write-Host "Using real Python $($selectedPython.Version) ($($selectedPython.Bits)-bit) from $($selectedPython.Path)"

if ($packaged -and -not $Check) {
    # A previous failed pip operation may have unusable metadata or mixed binaries.
    # Only this identity-validated environment is eligible for recreation.
    $existingValid = $false
    if (Test-Path -LiteralPath $venvPython -PathType Leaf) {
        $packagedEnvironment.ValidatePythonPath()
        $existingProbe = Invoke-PythonProbe -Executable $venvPython
        $issue = Get-PythonProbeIssue -Probe $existingProbe -ExpectedPrefix $venvRoot -RequireWorktree
        if ($null -eq $issue -and
            [StringComparer]::OrdinalIgnoreCase.Equals($existingProbe.base_prefix, $explicitProbe.base_prefix)) {
            & $venvPython $environmentCheck --packages-only --json *> $null
            $exitCode = $LASTEXITCODE
            $existingValid = $exitCode -eq 0
            if ($existingValid -and -not $BootstrapOnly) {
                & $venvPython -c "import torch, torchvision; assert torch.__version__ == '2.13.0+cu130'; assert torchvision.__version__ == '0.28.0+cu130'" *> $null
                $exitCode = $LASTEXITCODE
                $existingValid = $exitCode -eq 0
            }
            if ($existingValid -and -not $BootstrapOnly) {
                & $venvPython -m pip check *> $null
                $exitCode = $LASTEXITCODE
                $existingValid = $exitCode -eq 0
            }
        }
    }
    $packagedEnvironment.Deactivate()
    if (-not $existingValid) {
        $packagedEnvironment.ResetIncomplete()
        $packagedEnvironment.PrepareTemp()
    }
}

if (-not (Test-Path -LiteralPath $venvPython -PathType Leaf)) {
    if (-not $packaged -and (Test-Path -LiteralPath $venvRoot -PathType Container)) {
        throw "The checkout's .venv exists but is not a valid Python 3.13 environment. Remove only $venvRoot and rerun setup."
    }
    $bootstrapArguments = @()
    if (-not [string]::IsNullOrWhiteSpace($BasePython)) {
        $bootstrapArguments = @('-I')
    }
    & $selectedPython.Path @bootstrapArguments -m venv $venvRoot
    $exitCode = $LASTEXITCODE
    Assert-NativeSuccess $exitCode 'Python virtual environment creation'
    $createdEnvironment = $true
}
else {
    $createdEnvironment = $false
}

$localProbe = Invoke-PythonProbe -Executable $venvPython
$localIssue = Get-PythonProbeIssue -Probe $localProbe -ExpectedPrefix ([IO.Path]::GetFullPath($venvRoot)) -RequireWorktree
if ($null -ne $localIssue) {
    throw "The checkout's .venv is not a valid Python 3.13 virtual environment: $localIssue. Remove only $venvRoot and rerun setup."
}
if (-not [string]::IsNullOrWhiteSpace($BasePython) -and
    (-not [StringComparer]::OrdinalIgnoreCase.Equals($localProbe.base_prefix, $explicitProbe.base_prefix) -or
     $localProbe.implementation -ne 'cpython' -or $localProbe.free_threaded)) {
    throw 'The local Python environment is not based on the supplied private runtime. Recreate only this release environment.'
}

if ($BootstrapOnly) {
    Write-Host "Checkout-local Python environment is ready: $venvPython"
    exit 0
}

if ($Check) {
    $checkArguments = @($environmentCheck)
    if (-not [string]::IsNullOrWhiteSpace($GameRoot)) {
        $checkArguments += @('--game-root', $GameRoot)
    }
    if ($SelfContainedApp) {
        $checkArguments += '--self-contained-app'
    }
    & $venvPython @checkArguments
    $exitCode = $LASTEXITCODE
    Assert-NativeSuccess $exitCode 'Environment preflight'
    exit 0
}

if ($createdEnvironment -or $Force) {
    & $venvPython -m pip install --upgrade pip
    $exitCode = $LASTEXITCODE
    Assert-NativeSuccess $exitCode 'pip upgrade'
}

$packagesReady = $false
if (-not $Force) {
    $previousNativePreference = $PSNativeCommandUseErrorActionPreference
    $PSNativeCommandUseErrorActionPreference = $false
    & $venvPython $environmentCheck --packages-only --json *> $null
    $exitCode = $LASTEXITCODE
    $packagesReady = $exitCode -eq 0
    $PSNativeCommandUseErrorActionPreference = $previousNativePreference
}

if ($packagesReady) {
    Write-Host 'Pinned Python, CUDA, and DirectML packages are already installed; skipping package downloads.'
}
else {
    $torchArguments = @(
        '-m', 'pip', 'install', '--no-deps',
        'torch==2.13.0+cu130', 'torchvision==0.28.0+cu130',
        '--index-url', 'https://download.pytorch.org/whl/cu130'
    )
    if ($Force) {
        $torchArguments = @('-m', 'pip', 'install', '--force-reinstall', '--no-deps') +
            $torchArguments[4..($torchArguments.Count - 1)]
    }
    & $venvPython @torchArguments
    $exitCode = $LASTEXITCODE
    Assert-NativeSuccess $exitCode 'CUDA PyTorch installation'
    & $venvPython -m pip install --requirement (Join-Path $projectRoot 'requirements.txt')
    $exitCode = $LASTEXITCODE
    Assert-NativeSuccess $exitCode 'Requirements installation'
    & $venvPython -m pip install --editable $projectRoot
    $exitCode = $LASTEXITCODE
    Assert-NativeSuccess $exitCode 'Editable Texture Foundry installation'
}

& $venvPython -m pip check
$exitCode = $LASTEXITCODE
Assert-NativeSuccess $exitCode 'pip dependency check'
& $venvPython $environmentCheck --packages-only
$exitCode = $LASTEXITCODE
Assert-NativeSuccess $exitCode 'Package preflight'

if ($Models -eq 'current') {
    & $venvPython -m ffxi_texture_lab.download_models --only production
    $exitCode = $LASTEXITCODE
    Assert-NativeSuccess $exitCode 'Production model download'
}
elseif ($Models -eq 'all') {
    & $venvPython -m ffxi_texture_lab.download_models
    $exitCode = $LASTEXITCODE
    Assert-NativeSuccess $exitCode 'Model download'
}

if ($DownloadTexconv) {
    $texconvUrl = 'https://github.com/microsoft/DirectXTex/releases/download/may2026/texconv.exe'
    $texconvSha256 = 'dcfdec10244e02cf5037fba089c55fb7e1326b1c8181742d77d15fa5cb5eef06'
    $toolsDirectory = Join-Path $projectRoot 'tools'
    $texconvPath = Join-Path $toolsDirectory 'texconv.exe'
    $downloadPath = Join-Path $toolsDirectory 'texconv.exe.download'

    New-Item -ItemType Directory -Path $toolsDirectory -Force | Out-Null
    $existingHash = if (Test-Path -LiteralPath $texconvPath) {
        (Get-FileHash -Algorithm SHA256 -LiteralPath $texconvPath).Hash.ToLowerInvariant()
    }
    else {
        $null
    }

    if ($existingHash -ne $texconvSha256) {
        Write-Host "Downloading Microsoft DirectXTex texconv to $texconvPath"
        Invoke-WebRequest -Uri $texconvUrl -OutFile $downloadPath
        $downloadHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $downloadPath).Hash.ToLowerInvariant()
        if ($downloadHash -ne $texconvSha256) {
            throw "texconv SHA-256 check failed: $downloadHash; expected $texconvSha256"
        }
        Move-Item -LiteralPath $downloadPath -Destination $texconvPath -Force
    }
    Write-Host "texconv SHA-256: $texconvSha256"
}

if (-not $SelfContainedApp -and -not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Warning 'The Python environment is ready, but the .NET 10 SDK is required to run the source-development desktop app: https://dotnet.microsoft.com/download/dotnet/10.0'
}

if ($Models -eq 'none') {
    Write-Host 'No model weights were requested. Re-run with -Models current or -Models all when needed.'
}
if (-not $DownloadTexconv) {
    Write-Host 'texconv was not requested. Re-run with -DownloadTexconv before building DAT files.'
}
if ($packaged -or ($Models -ne 'none' -and $DownloadTexconv)) {
    $checkArguments = @($environmentCheck)
    if (-not [string]::IsNullOrWhiteSpace($GameRoot)) {
        $checkArguments += @('--game-root', $GameRoot)
    }
    if ($SelfContainedApp) {
        $checkArguments += '--self-contained-app'
    }
    & $venvPython @checkArguments
    $exitCode = $LASTEXITCODE
    Assert-NativeSuccess $exitCode 'Final environment preflight'
}
if ($packaged) { $packagedEnvironment.Activate() }
Write-Host 'Texture Foundry environment setup is complete.'
}
finally {
    $env:TEMP = $savedTemp
    $env:TMP = $savedTmp
    if ($null -ne $packagedEnvironment) {
        try {
            if (-not $Check) { $packagedEnvironment.CleanTemp() }
        }
        catch { Write-Warning "Setup temporary cleanup failed: $_" -WarningAction Continue }
        finally { $packagedEnvironment.Dispose() }
    }
    foreach ($name in $savedPythonEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($name, $savedPythonEnvironment[$name], 'Process')
    }
}
