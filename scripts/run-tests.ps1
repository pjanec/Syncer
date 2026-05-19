<#
.SYNOPSIS
    Run the SyncSystem test suite for a specific phase (or all phases).

.PARAMETER Phase
    Phase number to run (e.g. 1). When omitted all tests are run.

.PARAMETER NoBuild
    Skip the build step and run tests against the previously built assemblies.

.PARAMETER KeepArtifacts
    Keep test result files after the run (default: delete on success).

.PARAMETER Configuration
    Build configuration. Defaults to Release.

.EXAMPLE
    .\scripts\run-tests.ps1 -Phase 1
    .\scripts\run-tests.ps1 -NoBuild -Configuration Debug
#>
[CmdletBinding()]
param(
    [string] $Phase           = "",
    [switch] $NoBuild,
    [switch] $KeepArtifacts,
    [string] $Configuration  = "Release"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot    = $PSScriptRoot | Split-Path -Parent
$resultsDir  = Join-Path $repoRoot ".test-results"
$null = New-Item -ItemType Directory -Force -Path $resultsDir

Write-Host "=== SyncSystem Test Runner ===" -ForegroundColor Cyan
Write-Host "Configuration : $Configuration"
Write-Host "Phase filter  : $(if ($Phase) { $Phase } else { 'all' })"
Write-Host "Results dir   : $resultsDir"
Write-Host ""

# ── Build ──────────────────────────────────────────────────────────────────────
if (-not $NoBuild) {
    Write-Host "Building solution..." -ForegroundColor Yellow
    $buildArgs = @(
        "build", "$repoRoot\SyncSystem.sln",
        "-c", $Configuration,
        "--nologo"
    )
    & dotnet @buildArgs
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Build failed with exit code $LASTEXITCODE"
    }
}

# ── Test filter ────────────────────────────────────────────────────────────────
$filterArg = @()
if ($Phase -eq "1") {
    $filterArg = @("--filter", "Phase=1")
} elseif ($Phase -eq "2") {
    $filterArg = @("--filter", "Phase=2")
} elseif ($Phase -eq "1-2" -or $Phase -eq "1,2") {
    $filterArg = @("--filter", "Phase=1|Phase=2")
}
# Empty $Phase = run all tests (no filter)

# ── Run tests ──────────────────────────────────────────────────────────────────
Write-Host "`nRunning tests..." -ForegroundColor Yellow

$trxFile   = Join-Path $resultsDir "phase${Phase}-$(Get-Date -Format 'yyyyMMddHHmmss').trx"
$testArgs  = @(
    "test", "$repoRoot\SyncSystem.sln",
    "-c", $Configuration,
    "--no-build",
    "--logger", "console;verbosity=normal",
    "--logger", "trx;LogFileName=$trxFile",
    "--results-directory", $resultsDir
) + $filterArg

& dotnet @testArgs
$testExitCode = $LASTEXITCODE

# ── Report ─────────────────────────────────────────────────────────────────────
if ($testExitCode -eq 0) {
    Write-Host "`nAll tests PASSED." -ForegroundColor Green
    if (-not $KeepArtifacts) {
        Remove-Item $resultsDir -Recurse -Force -ErrorAction SilentlyContinue
    }
} else {
    Write-Host "`nOne or more tests FAILED (exit code $testExitCode)." -ForegroundColor Red
    Write-Host "Results: $resultsDir" -ForegroundColor Yellow
}

exit $testExitCode
