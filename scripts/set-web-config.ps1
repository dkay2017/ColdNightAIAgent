# azd prepackage hook for the web service: point the pages at the deployed API.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$api = $env:API_URL
if ([string]::IsNullOrWhiteSpace($api)) { Write-Host 'API_URL not set; leaving web/config.js unchanged.'; exit 0 }
@"
// Written by scripts/set-web-config.ps1 during deployment.
window.COLDNIGHT_API = "$api";
"@ | ForEach-Object { [System.IO.File]::WriteAllText((Join-Path $root 'web/config.js'), $_, (New-Object System.Text.UTF8Encoding($false))) }
Write-Host "web/config.js -> $api"
