<#
.SYNOPSIS  Fixes "CERTIFICATE_VERIFY_FAILED" from the Azure CLI on PCs where antivirus or a proxy re-signs HTTPS traffic.
.DESCRIPTION  Builds a CA bundle = the Azure CLI's own bundle + the certificate authorities Windows already trusts, and points
              REQUESTS_CA_BUNDLE at it for THIS PowerShell session only. Verification stays ON. Dot-source it: . ./scripts/fix-az-tls.ps1
#>
$azRoot = Split-Path (Split-Path (Get-Command az).Source -Parent) -Parent
$certifi = Get-ChildItem -Path $azRoot -Recurse -Filter cacert.pem -ErrorAction SilentlyContinue | Where-Object { $_.FullName -like '*certifi*' } | Select-Object -First 1
if (-not $certifi) { throw 'Could not find the Azure CLI certificate bundle.' }
$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine((Get-Content $certifi.FullName -Raw))
foreach ($store in 'Cert:\LocalMachine\Root', 'Cert:\CurrentUser\Root', 'Cert:\LocalMachine\CA', 'Cert:\CurrentUser\CA') {
  Get-ChildItem $store -ErrorAction SilentlyContinue | ForEach-Object {
    $b64 = [Convert]::ToBase64String($_.RawData, 'InsertLineBreaks')
    [void]$sb.AppendLine("-----BEGIN CERTIFICATE-----`n$b64`n-----END CERTIFICATE-----")
  }
}
$out = Join-Path $env:TEMP 'coldnight-ca-bundle.pem'
[IO.File]::WriteAllText($out, $sb.ToString())
$env:REQUESTS_CA_BUNDLE = $out
Write-Host "REQUESTS_CA_BUNDLE set for this session: $out" -ForegroundColor Green
