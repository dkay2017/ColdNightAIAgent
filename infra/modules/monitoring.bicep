// Log Analytics + Application Insights. Key-based ingestion is switched OFF: the app authenticates with its managed identity.
param location string
param tags object
param suffix string
param publisherPrincipalId string

// Monitoring Metrics Publisher
var metricsPublisher = '3913510d-42f4-4e42-8a64-420c390055eb'

resource logs 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: 'log-coldnight-${suffix}'
  location: location
  tags: tags
  properties: { sku: { name: 'PerGB2018' }, retentionInDays: 30 }
}

resource insights 'Microsoft.Insights/components@2020-02-02' = {
  name: 'appi-coldnight-${suffix}'
  location: location
  tags: tags
  kind: 'web'
  properties: {
    Application_Type: 'web'
    WorkspaceResourceId: logs.id
    DisableLocalAuth: true   // only Entra-authenticated telemetry is accepted
  }
}

resource publish 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: insights
  name: guid(insights.id, publisherPrincipalId, metricsPublisher)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', metricsPublisher)
    principalId: publisherPrincipalId
    principalType: 'ServicePrincipal'
  }
}

output logAnalyticsId string = logs.id
output logAnalyticsName string = logs.name
#disable-next-line outputs-should-not-contain-secrets
output appInsightsConnectionString string = insights.properties.ConnectionString  // an identifier, not a credential (local auth is disabled); stored in Key Vault by main.bicep
