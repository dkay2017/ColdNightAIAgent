# azd postdeploy hook: point the scheduled forecast-check job at the image azd just built for the API.
$ErrorActionPreference = 'Continue'
$rg = $env:AZURE_RESOURCE_GROUP; $api = $env:API_APP_NAME; $job = $env:WATCH_JOB_NAME
if (-not $rg -or -not $api -or -not $job) { Write-Host 'Environment values missing; skipping job update.'; exit 0 }
$image = az containerapp show -n $api -g $rg --query 'properties.template.containers[0].image' -o tsv
if (-not $image -or $image -like 'mcr.microsoft.com/*') { Write-Host 'API still has the placeholder image; skipping job update.'; exit 0 }
# The job's '--watch' argument is set in infra/modules/apps.bicep; only the image changes here.
az containerapp job update -n $job -g $rg --image $image -o none
if ($LASTEXITCODE -ne 0) { throw "Updating the job image failed (exit $LASTEXITCODE)." }
Write-Host "Job $job now runs $image"
Write-Host "API:       $env:API_URL"
Write-Host "Dashboard: $env:WEB_URL"
Write-Host "Evidence:  $env:WEB_URL/evidence.html"
