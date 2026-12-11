// Cold Night AI Agent — infrastructure entry point (subscription scope).
//
// What this deploys (design: docs, section 9.4):
//   monitoring  Log Analytics + Application Insights
//   identity    one user-assigned managed identity for the API and the job
//   keyvault    Key Vault (RBAC only) for the few values that must be strings; the identity can read secrets
//   data        Cosmos DB serverless, keyless (local auth off), containers: memory, ledger, plans
//   registry    Container Registry (Basic); the identity may pull
//   apps        Container Apps environment, the API app, and a scheduled forecast-check job
//   web         Static Web App (coordinator dashboard + evidence page)
//   openai      OPTIONAL (deployModel=true): small keyless Azure OpenAI deployment (gpt-4.1-mini)
//   foundry     OPTIONAL: grants the identity access to an existing Foundry / Azure OpenAI account
//
// Security: no passwords or keys. Cosmos (local auth off), registry (admin off), model, telemetry (local auth off) and
// Key Vault all use managed identity / Entra. Not built: private networking, multi-region failover, WAF.
//
// Deploy:  azd up        (see docs/runbooks/deploy.md)
// Plain az:
//   az deployment sub create --location uksouth --template-file infra/main.bicep --parameters infra/main.parameters.json

targetScope = 'subscription'

@minLength(1)
@maxLength(20)
@description('Environment name. Derives resource names and is the azd environment name.')
param environmentName string

@minLength(1)
@description('Primary location, for example uksouth.')
param location string

@description('Resource group to create or use.')
param resourceGroupName string = 'rg-coldnight-${environmentName}'

@description('Object id of the person running azd. Gets Cosmos data access so you can inspect data.')
param deployerPrincipalId string = ''

@description('Existing Foundry / Azure OpenAI account name. Empty = run in offline mode (no model).')
param foundryAccountName string = ''

@description('Resource group of that account. Defaults to the same group.')
param foundryResourceGroup string = ''

@description('Model deployment name on that account, for example gpt-4.1-mini.')
param modelDeploymentName string = ''

@description('Endpoint of that account, for example https://myaccount.openai.azure.com')
param modelEndpoint string = ''

@description('Create a small keyless Azure OpenAI model deployment (gpt-4.1-mini) in this resource group.')
@allowed([ 'true', 'false' ])
param deployModel string = 'false'

@description('Council trigger values. Confirm against the council policy.')
param triggerSwepC string = '0'
param triggerSevereC string = '-4'
param triggerNights string = '1'

@description('Cron schedule for the forecast check (UTC). Default: every 30 minutes.')
param watchCron string = '*/30 * * * *'

@allowed([ 'Free', 'Standard' ])
param staticWebAppSku string = 'Standard'

@description('Static Web Apps are only available in a few regions.')
@allowed([ 'westeurope', 'centralus', 'eastus2', 'westus2', 'eastasia' ])
param staticWebAppLocation string = 'westeurope'

@description('Image of the API. azd fills this with the last built image so re-provisioning does not reset it to the placeholder.')
param apiImage string = 'mcr.microsoft.com/azuredocs/containerapps-helloworld:latest'

param tags object = {}

var suffix = toLower(uniqueString(subscription().id, resourceGroupName))
var allTags = union({ 'azd-env-name': environmentName, app: 'cold-night' }, tags)

resource rg 'Microsoft.Resources/resourceGroups@2024-03-01' = {
  name: resourceGroupName
  location: location
  tags: allTags
}

module identity './modules/identity.bicep' = {
  name: 'identity'
  scope: rg
  params: { location: location, tags: allTags, suffix: suffix }
}

module monitoring './modules/monitoring.bicep' = {
  name: 'monitoring'
  scope: rg
  params: { location: location, tags: allTags, suffix: suffix, publisherPrincipalId: identity.outputs.principalId }
}

module keyvault './modules/keyvault.bicep' = {
  name: 'keyvault'
  scope: rg
  params: {
    location: location
    tags: allTags
    suffix: suffix
    readerPrincipalId: identity.outputs.principalId
    appInsightsConnectionString: monitoring.outputs.appInsightsConnectionString
  }
}

module data './modules/data.bicep' = {
  name: 'data'
  scope: rg
  params: {
    location: location
    tags: allTags
    suffix: suffix
    appPrincipalId: identity.outputs.principalId
    deployerPrincipalId: deployerPrincipalId
  }
}

module registry './modules/registry.bicep' = {
  name: 'registry'
  scope: rg
  params: { location: location, tags: allTags, suffix: suffix, pullPrincipalId: identity.outputs.principalId }
}

module web './modules/web.bicep' = {
  name: 'web'
  scope: rg
  params: { location: staticWebAppLocation, tags: allTags, suffix: suffix, sku: staticWebAppSku }
}

module openai './modules/openai.bicep' = if (deployModel == 'true') {
  name: 'openai'
  scope: rg
  params: { location: location, tags: allTags, suffix: suffix, appPrincipalId: identity.outputs.principalId, deployerPrincipalId: deployerPrincipalId }
}

var modelEndpointFinal = deployModel == 'true' ? openai!.outputs.endpoint : modelEndpoint
var modelDeploymentFinal = deployModel == 'true' ? openai!.outputs.deploymentName : modelDeploymentName

module apps './modules/apps.bicep' = {
  name: 'apps'
  scope: rg
  params: {
    location: location
    tags: allTags
    suffix: suffix
    logAnalyticsId: monitoring.outputs.logAnalyticsId
    appInsightsSecretUri: keyvault.outputs.appInsightsSecretUri
    identityId: identity.outputs.id
    identityClientId: identity.outputs.clientId
    registryLoginServer: registry.outputs.loginServer
    cosmosEndpoint: data.outputs.endpoint
    modelEndpoint: modelEndpointFinal
    modelDeploymentName: modelDeploymentFinal
    triggerSwepC: triggerSwepC
    triggerSevereC: triggerSevereC
    triggerNights: triggerNights
    watchCron: watchCron
    apiImage: apiImage
    webOrigin: 'https://${web.outputs.defaultHostname}'
  }
}

// Optional: let the identity call the model deployment (keyless).
module foundry './modules/foundry.bicep' = if (!empty(foundryAccountName)) {
  name: 'foundry'
  scope: resourceGroup(empty(foundryResourceGroup) ? resourceGroupName : foundryResourceGroup)
  params: { accountName: foundryAccountName, principalId: identity.outputs.principalId }
}

// ---- outputs: read by azd and by scripts/post-deploy.ps1 -----------------------------------------
output AZURE_LOCATION string = location
output AZURE_RESOURCE_GROUP string = rg.name
output AZURE_CONTAINER_REGISTRY_ENDPOINT string = registry.outputs.loginServer
output AZURE_CONTAINER_REGISTRY_NAME string = registry.outputs.name
output API_URL string = apps.outputs.apiUrl
output API_APP_NAME string = apps.outputs.apiName
output WATCH_JOB_NAME string = apps.outputs.jobName
output WEB_URL string = 'https://${web.outputs.defaultHostname}'
output COSMOS_ENDPOINT string = data.outputs.endpoint
output KEY_VAULT_NAME string = keyvault.outputs.name
output MODEL_ENDPOINT string = modelEndpointFinal
output MODEL_DEPLOYMENT_NAME string = modelDeploymentFinal
