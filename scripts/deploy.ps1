<#
.SYNOPSIS  One-command deployment to Azure with azd. See docs/runbooks/deploy.md.
.EXAMPLE   ./scripts/deploy.ps1 -Environment dec2026 -Location uksouth -Subscription <subscription id>
           ./scripts/deploy.ps1 -Environment dec2026 -Subscription <id> -InfraOnly      # create the resources only
           ./scripts/deploy.ps1 -Environment dec2026 -Subscription <id> -FoundryAccount <acct> -ModelDeployment <dep> -ModelEndpoint https://<acct>.openai.azure.com
#>
param(
  [Parameter(Mandatory)][string]$Environment,
  [string]$Location = 'uksouth',
  [string]$Subscription = '',
  [string]$StaticWebAppLocation = 'centralus',   # westeurope is closed to new customers on some subscriptions
  [string]$FoundryAccount = '', [string]$FoundryResourceGroup = '', [string]$ModelDeployment = '', [string]$ModelEndpoint = '',
  [switch]$InfraOnly, [switch]$Preview, [switch]$SkipEvidence
)
$ErrorActionPreference = 'Continue'      # Windows PowerShell 5.1 turns native stderr into errors under 'Stop'; we check exit codes instead
$env:AZD_SKIP_UPDATE_CHECK = 'true'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root
function Run([scriptblock]$b, [string]$what) { & $b; if ($LASTEXITCODE -ne 0) { throw "$what failed (exit $LASTEXITCODE)" } }
foreach ($t in 'az', 'azd', 'dotnet') { if (-not (Get-Command $t -ErrorAction SilentlyContinue)) { throw "$t is not installed." } }

Write-Host '== Checking sign-in' -ForegroundColor Cyan
az account show -o none 2>$null
if ($LASTEXITCODE -ne 0) { Write-Host 'If az fails with CERTIFICATE_VERIFY_FAILED, run: . ./scripts/fix-az-tls.ps1'; Run { az login } 'az login' }
azd auth login --check-status 2>$null | Out-Null
if ($LASTEXITCODE -ne 0) { Run { azd auth login } 'azd auth login' }

if (-not $SkipEvidence -and -not $InfraOnly) {
  Write-Host '== Gate: tests and evaluation must pass before anything is deployed' -ForegroundColor Cyan
  Run { & "$PSScriptRoot/evidence.ps1" } 'evidence gate'
}

$existing = (azd env list --output json 2>$null | ConvertFrom-Json) | Where-Object { $_.Name -eq $Environment }
if (-not $existing) {
  $a = @('env', 'new', $Environment, '--location', $Location); if ($Subscription) { $a += @('--subscription', $Subscription) }
  Run { azd @a } 'azd env new'
}
Run { azd env select $Environment } 'azd env select'
azd env set AZURE_LOCATION $Location | Out-Null
azd env set STATIC_WEB_APP_LOCATION $StaticWebAppLocation | Out-Null
if ($Subscription) { azd env set AZURE_SUBSCRIPTION_ID $Subscription | Out-Null; az account set --subscription $Subscription }
$me = az ad signed-in-user show --query id -o tsv 2>$null; if ($me) { azd env set AZURE_PRINCIPAL_ID $me | Out-Null }
if ($FoundryAccount)       { azd env set FOUNDRY_ACCOUNT_NAME $FoundryAccount | Out-Null }
if ($FoundryResourceGroup) { azd env set FOUNDRY_RESOURCE_GROUP $FoundryResourceGroup | Out-Null }
if ($ModelDeployment)      { azd env set MODEL_DEPLOYMENT_NAME $ModelDeployment | Out-Null }
if ($ModelEndpoint)        { azd env set MODEL_ENDPOINT $ModelEndpoint | Out-Null }

if ($Preview)   { Run { azd provision --preview --no-prompt } 'preview'; return }
if ($InfraOnly) { Write-Host '== Provisioning resources only' -ForegroundColor Cyan; Run { azd provision --no-prompt } 'azd provision'; Write-Host 'Resources created. Deploy the app with: azd deploy --no-prompt' -ForegroundColor Green; return }
Write-Host '== azd up (provision + build image in Azure + deploy API and pages)' -ForegroundColor Cyan
Run { azd up --no-prompt } 'azd up'
Write-Host "`nDone. Verify with ./scripts/smoke-test.ps1 -Api <API_URL> -Web <WEB_URL>  (azd env get-values)" -ForegroundColor Green
