[CmdletBinding()]
param(
    [string]$GameRoot,
    [switch]$SkipSetup,
    [switch]$NoLaunch,
    [switch]$NoShortcut
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$projectRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$runtimeManifest = Join-Path $projectRoot 'texturelab.runtime.json'
$appPath = Join-Path $projectRoot 'app\FFXI Texture Foundry.exe'
$setupScript = Join-Path $projectRoot 'scripts\setup.ps1'

if (-not (Test-Path -LiteralPath $runtimeManifest -PathType Leaf)) {
    throw 'This installer must be run from an extracted FFXI Texture Foundry user release.'
}
if (-not (Test-Path -LiteralPath $appPath -PathType Leaf)) {
    throw "The packaged application is missing: $appPath"
}

# A browser marks the downloaded zip as coming from the Internet, and Explorer copies that mark
# onto every extracted file. Windows then shows "Open File - Security Warning" whenever the app
# starts through the shell: the launch at the end of this script and every desktop-shortcut
# launch. Running this installer is the user's decision to trust this release, so clear the mark
# from the release's own files. Library data under work\ is never downloaded and is not walked.
$unblockErrors = @()
Get-ChildItem -LiteralPath $projectRoot -Force |
    Where-Object { -not ($_.PSIsContainer -and $_.Name -eq 'work') } |
    ForEach-Object {
        if ($_.PSIsContainer) { Get-ChildItem -LiteralPath $_.FullName -Recurse -File -Force } else { $_ }
    } |
    Unblock-File -ErrorAction SilentlyContinue -ErrorVariable +unblockErrors
if ($unblockErrors.Count -gt 0) {
    Write-Warning ("Windows may ask for confirmation when Texture Foundry starts: " +
        "$($unblockErrors.Count) file(s) kept their downloaded-file mark.")
}

if (-not ('FFXITextureLab.Core.PackagedEnvironment' -as [type])) {
    Add-Type -Path (Join-Path $PSScriptRoot 'PackagedEnvironment.cs')
}

if (-not $SkipSetup) {
    $setupArguments = @{
        Models = 'current'
        DownloadTexconv = $true
        SelfContainedApp = $true
        BasePython = (Join-Path $projectRoot 'runtime\python\tools\python.exe')
    }
    if (-not [string]::IsNullOrWhiteSpace($GameRoot)) {
        $setupArguments.GameRoot = $GameRoot
    }
    & $setupScript @setupArguments
    $setupExit = $LASTEXITCODE
    if ($setupExit -ne 0) {
        throw "Texture Foundry setup failed with exit code $setupExit"
    }
}

if (-not [string]::IsNullOrWhiteSpace($GameRoot)) {
    $gameRootPath = (Resolve-Path -LiteralPath $GameRoot).Path
    $python = [FFXITextureLab.Core.PackagedEnvironment]::ResolvePython($projectRoot)
    $catalogDirectory = Join-Path $projectRoot 'work\dat-catalog'
    New-Item -ItemType Directory -Path $catalogDirectory -Force | Out-Null
    $rootBytes = [Text.Encoding]::UTF8.GetBytes($gameRootPath.ToUpperInvariant())
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $catalogKey = ([BitConverter]::ToString($sha.ComputeHash($rootBytes))).Replace('-', '').Substring(0, 12).ToLowerInvariant() }
    finally { $sha.Dispose() }
    $catalogPath = Join-Path $catalogDirectory "starter-$catalogKey.json"
    & $python -m ffxi_texture_lab.catalog_bootstrap `
        --game-root $gameRootPath `
        --output $catalogPath `
        --verified-identities (Join-Path $projectRoot 'config\dat_identities.json') `
        --identity-index (Join-Path $projectRoot 'config\catalog_identity_index.json') `
        --collection-definitions (Join-Path $projectRoot 'config\collection_definitions.json') `
        --excluded-dats (Join-Path $projectRoot 'config\ui_map_dat_exclusions.json')
    $catalogExit = $LASTEXITCODE
    if ($catalogExit -ne 0) {
        throw "Local DAT catalog creation failed with exit code $catalogExit"
    }
}

if (-not $NoShortcut) {
$desktopRoot = [Environment]::GetFolderPath([Environment+SpecialFolder]::DesktopDirectory)
if ([string]::IsNullOrWhiteSpace($desktopRoot) -or -not (Test-Path -LiteralPath $desktopRoot -PathType Container)) {
    throw 'The current Windows desktop folder could not be resolved.'
}
$shortcutPath = Join-Path $desktopRoot 'FFXI Texture Foundry.lnk'
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($shortcutPath)
$shortcut.TargetPath = $appPath
$shortcut.WorkingDirectory = $projectRoot
$shortcut.Description = 'FFXI Texture Foundry — restoration-only FFXI texture tool'
$shortcut.IconLocation = "$appPath,0"
$shortcut.WindowStyle = 1
$shortcut.Save()

$verified = $shell.CreateShortcut($shortcutPath)
if (-not [string]::Equals(
    [IO.Path]::GetFullPath($verified.TargetPath),
    [IO.Path]::GetFullPath($appPath),
    [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Desktop shortcut target verification failed.'
}
}

Write-Host ''
Write-Host 'FFXI Texture Foundry is ready.'
Write-Host "Shortcut: $shortcutPath"
Write-Host 'The application is a restoration-only FFXI texture tool. Creative detail remains disabled.'
if ([string]::IsNullOrWhiteSpace($GameRoot)) {
    Write-Host 'Choose your FFXI folder in the app. The first use of the Select page can build its local read-only catalog.'
}

if (-not $NoLaunch) {
    Start-Process -FilePath $appPath -WorkingDirectory $projectRoot
}
