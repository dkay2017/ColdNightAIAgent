// Azure OpenAI account + one small chat model deployment, KEYLESS (local auth off). Used for the Messenger's wording polish
// and for the single-prompt comparison in the evaluation. Capacity is only a rate limit (billed per token): 50 = 50K tokens per minute. 10 throttled the parallel polish calls.
param location string
param tags object
param suffix string
param modelName string = 'gpt-4.1-mini'
param modelVersion string = '2025-04-14'
param capacity int = 50
param appPrincipalId string
param deployerPrincipalId string = ''

// Cognitive Services OpenAI User
var openAiUser = '5e0bd9bd-7b93-4f28-af87-19fc36ad61bd'

resource account 'Microsoft.CognitiveServices/accounts@2024-10-01' = {
  name: 'oai-coldnight-${suffix}'
  location: location
  tags: tags
  kind: 'OpenAI'
  sku: { name: 'S0' }
  properties: {
    customSubDomainName: 'oai-coldnight-${suffix}'
    disableLocalAuth: true
    publicNetworkAccess: 'Enabled'
  }
}

resource deployment 'Microsoft.CognitiveServices/accounts/deployments@2024-10-01' = {
  parent: account
  name: modelName
  sku: { name: 'Standard', capacity: capacity }
  properties: { model: { format: 'OpenAI', name: modelName, version: modelVersion } }
}

resource appRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: account
  name: guid(account.id, appPrincipalId, openAiUser)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', openAiUser)
    principalId: appPrincipalId
    principalType: 'ServicePrincipal'
  }
}

resource deployerRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (!empty(deployerPrincipalId)) {
  scope: account
  name: guid(account.id, deployerPrincipalId, openAiUser)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', openAiUser)
    principalId: deployerPrincipalId
    principalType: 'User'
  }
}

output endpoint string = account.properties.endpoint
output deploymentName string = deployment.name
