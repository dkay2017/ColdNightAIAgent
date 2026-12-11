<#
.SYNOPSIS  Runs the unit tests and the evaluation, and publishes the results where the evidence page reads them.
.EXAMPLE   ./scripts/evidence.ps1                 # tests + evaluation (uses the network for real weather)
           ./scripts/evidence.ps1 -NoNetwork      # offline: skips the real-weather rows
           ./scripts/evidence.ps1 -SkipTests
Outputs:   eval/results/latest.json + latest.md, web/evidence/latest.json, web/evidence/tests.json
#>
param([switch]$SkipTests, [switch]$NoNetwork, [switch]$GateOnly)   # -GateOnly: tests + evaluation as a pass/fail gate WITHOUT touching the published evidence files
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root
New-Item -ItemType Directory -Force -Path 'web/evidence', 'eval/results', 'eval/gate' | Out-Null

if (-not $SkipTests) {
    Write-Host '== Unit tests' -ForegroundColor Cyan
    $out = (dotnet test tests/ColdNight.Tests --nologo 2>&1 | Out-String)
    Write-Host $out
    $m = [regex]::Match($out, '(Passed|Failed)!\s*-\s*Failed:\s*(\d+),\s*Passed:\s*(\d+),\s*Skipped:\s*(\d+),\s*Total:\s*(\d+)')
    if (-not $m.Success) { throw 'Could not read the test result.' }
    $t = [ordered]@{ failed = [int]$m.Groups[2].Value; passed = [int]$m.Groups[3].Value; skipped = [int]$m.Groups[4].Value; total = [int]$m.Groups[5].Value; runAt = (Get-Date).ToUniversalTime().ToString('u') }
    if (-not $GateOnly) {
        [System.IO.File]::WriteAllText((Join-Path $root 'web/evidence/tests.json'), ($t | ConvertTo-Json), (New-Object System.Text.UTF8Encoding($false)))
        Copy-Item 'web/evidence/tests.json' 'eval/results/tests.json' -Force
    }
    if ($t.failed -gt 0) { throw "$($t.failed) test(s) failed." }
}

Write-Host '== Evaluation' -ForegroundColor Cyan
$args2 = @('--strict')
if ($GateOnly) { $args2 += @('--out', 'eval/gate', '--web', 'eval/gate') }
if ($NoNetwork) { $args2 += '--no-network' }
dotnet run --project src/ColdNight.Eval -- @args2
if ($LASTEXITCODE -ne 0) { throw 'Evaluation gate FAILED.' }
Write-Host "`nEvidence written to web/evidence/ and eval/results/." -ForegroundColor Green
