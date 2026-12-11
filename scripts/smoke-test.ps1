<#
.SYNOPSIS  Checks a deployed (or local) Cold Night end to end: health, plan, approval gate, memory, ledger, pages.
.EXAMPLE   ./scripts/smoke-test.ps1 -Api https://ca-coldnight-api-xxxx.<region>.azurecontainerapps.io -Web https://xxxx.azurestaticapps.net
           ./scripts/smoke-test.ps1 -Api http://localhost:5099 -Web http://localhost:5099
Exit code 0 = all checks passed.
#>
param([string]$Api = $env:API_URL, [string]$Web = $env:WEB_URL)
$ErrorActionPreference = 'Stop'
if (-not $Api) { throw 'Pass -Api (or set API_URL).' }
$fail = 0
function Check($name, [scriptblock]$f) { try { $r = & $f; if ($r) { Write-Host "PASS  $name" -ForegroundColor Green } else { Write-Host "FAIL  $name" -ForegroundColor Red; $script:fail++ } } catch { Write-Host "FAIL  $name :: $($_.Exception.Message)" -ForegroundColor Red; $script:fail++ } }
function Post($p, $b) { Invoke-RestMethod -Method Post -Uri "$Api$p" -ContentType 'application/json' -Body ($b | ConvertTo-Json) }
$h = $null
Check 'health' { $script:h = Invoke-RestMethod "$Api/api/health"; $script:h.status -eq 'ok' }
Write-Host "      model: $($h.model)  store: $($h.store)"
$plan = $null
Check 'build hero plan (awaiting approval, no violations)' { $script:plan = (Post '/api/plans' @{ scenarioId = 'hero' }).plan; $script:plan.status -eq 'AwaitingApproval' -and $script:plan.violations.Count -eq 0 }
Check 'approval needs a name' { try { Post "/api/plans/$($plan.planId)/approve" @{ approver = ''; openContingency = $false } | Out-Null; $false } catch { $true } }
Check 'approve with the hall open' { $v = (Post "/api/plans/$($plan.planId)/approve" @{ approver = 'Smoke test'; openContingency = $true; note = 'smoke' }).plan; $v.status -eq 'Approved' -and $v.beds.bedsUsed -gt $plan.beds.bedsUsed }
Check 'record outcome' { (Post "/api/plans/$($plan.planId)/outcome" @{}).recorded }
Check 'memory has learned' { (Invoke-RestMethod "$Api/api/memory").Count -gt 0 }
Check 'ledger has the approval' { (Invoke-RestMethod "$Api/api/ledger?planId=$($plan.planId)") | Where-Object { $_.action -eq 'approved' } | ForEach-Object { $true } }
Check 'mild night makes no plan' { (Post '/api/plans' @{ scenarioId = 'mild' }).plan.messages.Count -eq 0 }
if ($Web) {
  Check 'dashboard page' { (Invoke-WebRequest "$Web/" -UseBasicParsing).StatusCode -eq 200 }
  Check 'evidence page' { (Invoke-WebRequest "$Web/evidence.html" -UseBasicParsing).StatusCode -eq 200 }
  Check 'evidence data' { (Invoke-RestMethod "$Web/evidence/latest.json").summary.scenarios -eq 10 }
}
if ($fail -gt 0) { Write-Host "$fail check(s) failed." -ForegroundColor Red; exit 1 } else { Write-Host 'All checks passed.' -ForegroundColor Green }
