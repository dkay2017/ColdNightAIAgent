// Key Vault for the few values that must exist as strings. RBAC only (no access policies); the app identity can READ secrets, nothing else.
// There are no passwords or keys in this project: Cosmos, the registry, the model and telemetry all use managed identity.
param location string
param tags object
param suffix string
param readerPrincipalId string
@secure()
param appInsightsConnectionString string

// Key Vault Secrets User
var secretsUser = '4633458b-17de-408a-b874-0445c86b69e6'

resource kv 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: 'kv-cn-${take(suffix, 13)}'
  location: location
  tags: tags
  properties: {
    tenantId: subscription().tenantId
    sku: { family: 'A', name: 'standard' }
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 7
    publicNetworkAccess: 'Enabled'
  }
}

resource aiSecret 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: kv
  name: 'appinsights-connection-string'
  properties: { value: appInsightsConnectionString, contentType: 'text/plain' }
}

resource read 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: kv
  name: guid(kv.id, readerPrincipalId, secretsUser)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', secretsUser)
    principalId: readerPrincipalId
    principalType: 'ServicePrincipal'
  }
}

output name string = kv.name
output appInsightsSecretUri string = '${kv.properties.vaultUri}secrets/appinsights-connection-string'
