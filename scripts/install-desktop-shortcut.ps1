[CmdletBinding()]
param(
    [switch]$SkipPublish,
    [string]$ShortcutName = 'FFXI Texture Foundry'
)

$ErrorActionPreference = 'Stop'

$scriptRoot = Split-Path -Parent $PSCommandPath
$projectRoot = (Resolve-Path -LiteralPath (Join-Path $scriptRoot '..')).Path
$appProject = Join-Path $projectRoot 'app\FFXITextureLab\FFXITextureLab.csproj'
$releaseRoot = Join-Path $projectRoot 'app\FFXITextureLab\bin\Release\net10.0-windows\win-x64\desktop-releases'

if (-not $SkipPublish) {
    $releaseStamp = Get-Date -Format 'yyyyMMdd-HHmmss-fff'
    $publishRoot = Join-Path $releaseRoot $releaseStamp
    Write-Host 'Publishing FFXI Texture Foundry for Windows...'
    & dotnet publish $appProject -c Release -r win-x64 --self-contained false --output $publishRoot
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE"
    }
}
else {
    $publishRoot = Get-ChildItem -LiteralPath $releaseRoot -Directory -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTimeUtc -Descending |
        Select-Object -First 1 -ExpandProperty FullName
    if ([string]::IsNullOrWhiteSpace($publishRoot)) {
        throw "No staged desktop release exists under: $releaseRoot"
    }
}

$publishedExe = Join-Path $publishRoot 'FFXI Texture Foundry.exe'

if (-not (Test-Path -LiteralPath $publishedExe -PathType Leaf)) {
    throw "Published application was not found: $publishedExe"
}

$desktopRoot = [Environment]::GetFolderPath([Environment+SpecialFolder]::DesktopDirectory)
if ([string]::IsNullOrWhiteSpace($desktopRoot) -or -not (Test-Path -LiteralPath $desktopRoot -PathType Container)) {
    throw "The current user's Windows desktop folder could not be resolved."
}

$shortcutPath = Join-Path $desktopRoot ($ShortcutName + '.lnk')
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($shortcutPath)
$shortcut.TargetPath = $publishedExe
$shortcut.WorkingDirectory = $projectRoot
$shortcut.Description = 'FFXI Texture Foundry'
$shortcut.IconLocation = "$publishedExe,0"
$shortcut.WindowStyle = 1
$shortcut.Save()

$verified = $shell.CreateShortcut($shortcutPath)
$expectedTarget = [System.IO.Path]::GetFullPath($publishedExe)
$actualTarget = [System.IO.Path]::GetFullPath($verified.TargetPath)
$expectedWorkingDirectory = [System.IO.Path]::GetFullPath($projectRoot)
$actualWorkingDirectory = [System.IO.Path]::GetFullPath($verified.WorkingDirectory)

if (-not [string]::Equals($actualTarget, $expectedTarget, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Shortcut target verification failed. Expected '$expectedTarget'; found '$actualTarget'."
}
if (-not [string]::Equals($actualWorkingDirectory, $expectedWorkingDirectory, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Shortcut working-directory verification failed. Expected '$expectedWorkingDirectory'; found '$actualWorkingDirectory'."
}

Write-Host 'Desktop shortcut installed and verified.'
Write-Host "Shortcut: $shortcutPath"
Write-Host "Application: $publishedExe"
