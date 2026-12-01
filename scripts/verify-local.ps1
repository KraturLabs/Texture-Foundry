[CmdletBinding()]
param(
    [switch]$Fast,
    [switch]$IncludeEligibilityParity,
    [switch]$FailureProbe,
    [switch]$IncludeLongRunning,
    [switch]$SkipLongRunning
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $PSScriptRoot
Set-Location $projectRoot
$runRoot = Join-Path $projectRoot ("work\verification\" + (Get-Date -Format "yyyyMMdd-HHmmss"))
New-Item -ItemType Directory -Path $runRoot -Force | Out-Null
$pytestTemp = Join-Path $runRoot "pytest-temp"

function Invoke-VerificationStep {
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][scriptblock]$Command
    )
    $log = Join-Path $runRoot ($Name + ".log")
    Write-Host "== $Name =="
    & $Command *>&1 | Tee-Object -FilePath $log
    if ($LASTEXITCODE -ne 0) {
        throw "$Name failed with exit code $LASTEXITCODE. See $log"
    }
}

try {
    if ($Fast -and $IncludeEligibilityParity) {
        throw "The fast CI lane cannot run the preserved local eligibility-parity audit. Use the full verifier."
    }
    if ($IncludeLongRunning -and $SkipLongRunning) {
        throw "Choose either -IncludeLongRunning or the legacy -SkipLongRunning switch, not both."
    }
    if ($FailureProbe) {
        Invoke-VerificationStep "failure-probe" { & powershell -NoProfile -NonInteractive -Command "exit 23" }
    }
    Invoke-VerificationStep "release-build" { & dotnet build .\FFXITextureLab.slnx -c Release }
    Invoke-VerificationStep "core-smoke" { & dotnet run --project .\app\FFXITextureLab.SmokeTests\FFXITextureLab.SmokeTests.csproj -c Release }
    Invoke-VerificationStep "core-unit-tests" {
        $testArguments = if ($IncludeLongRunning) { @() } else { @('--filter', 'Category!=LongRunning') }
        & dotnet test .\app\FFXITextureLab.Core.Tests\FFXITextureLab.Core.Tests.csproj -c Release @testArguments
    }
    if ($Fast) {
        Invoke-VerificationStep "python-tests-fast" {
            $previousImportBlock = $env:FFXI_TEXTURE_LAB_BLOCK_GPU_IMPORTS
            try {
                $env:FFXI_TEXTURE_LAB_BLOCK_GPU_IMPORTS = "1"
                & .\.venv\Scripts\python.exe -m pytest -q tests `
                    --basetemp $pytestTemp `
                    --ignore=tests/test_app_worker.py `
                    --ignore=tests/test_approved_pack.py `
                    --ignore=tests/test_m2_pack.py `
                    --ignore=tests/test_upscaler_challenge.py
            }
            finally {
                if ($null -eq $previousImportBlock) {
                    Remove-Item Env:FFXI_TEXTURE_LAB_BLOCK_GPU_IMPORTS -ErrorAction SilentlyContinue
                }
                else {
                    $env:FFXI_TEXTURE_LAB_BLOCK_GPU_IMPORTS = $previousImportBlock
                }
            }
        }
    }
    else {
        Invoke-VerificationStep "python-tests" {
            & .\.venv\Scripts\python.exe -m pytest -q tests --basetemp $pytestTemp
        }
    }
    if ($IncludeEligibilityParity) {
        $audit = Join-Path $projectRoot "work\eligibility-audit\audit-report.json"
        if (-not (Test-Path -LiteralPath $audit -PathType Leaf)) {
            throw "Eligibility parity was requested but the local audit report is absent: $audit"
        }
        Invoke-VerificationStep "eligibility-parity" {
            & .\.venv\Scripts\python.exe -m ffxi_texture_lab.audit_eligibility `
                --catalog work\dat-catalog\catalog.json `
                --output work\eligibility-audit\audit-report.json `
                --verify-parity
        }
    }
    Write-Host "Verification passed. Logs: $runRoot"
    exit 0
}
catch {
    Write-Error $_
    Write-Host "Verification failed. Logs: $runRoot"
    exit 1
}
