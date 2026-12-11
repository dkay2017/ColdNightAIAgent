<#
.SYNOPSIS  Builds and runs the API and both pages on http://localhost:5099
.EXAMPLE   ./scripts/run-local.ps1
           $env:MODEL__ENDPOINT='https://<account>.openai.azure.com'; $env:MODEL__DEPLOYMENT='<deployment>'; ./scripts/run-local.ps1   # with AI wording polish (az login first)
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root
dotnet build ColdNight.sln --nologo -v q
$env:ASPNETCORE_URLS = 'http://localhost:5099'
Write-Host 'Dashboard: http://localhost:5099   Evidence: http://localhost:5099/evidence.html' -ForegroundColor Green
dotnet run --project src/ColdNight.App --no-build --no-launch-profile
