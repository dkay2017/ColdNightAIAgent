// Container Apps: the API (always one replica, so in-flight plans survive) and a scheduled forecast-check job.
// The first deploy uses a placeholder image; azd deploy swaps in the built image and later provisions keep it (apiImage); scripts/post-deploy.ps1
// points the job at the same image.
param location string
param tags object
param suffix string
param logAnalyticsId string
param appInsightsSecretUri string
param identityId string
param identityClientId string
param registryLoginServer string
param cosmosEndpoint string
param modelEndpoint string = ''
param modelDeploymentName string = ''
param triggerSwepC string
param triggerSevereC string
param triggerNights string
param watchCron string
param apiImage string = 'mcr.microsoft.com/azuredocs/containerapps-helloworld:latest'
param webOrigin string


resource env 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: 'cae-coldnight-${suffix}'
  location: location
  tags: tags
  properties: {
    // Logs go through Azure Monitor diagnostic settings: no workspace shared key is stored anywhere.
    appLogsConfiguration: { destination: 'azure-monitor' }
  }
}

resource envLogs 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  scope: env
  name: 'to-log-analytics'
  properties: {
    workspaceId: logAnalyticsId
    logs: [
      { category: 'ContainerAppConsoleLogs', enabled: true }
      { category: 'ContainerAppSystemLogs', enabled: true }
    ]
  }
}

// Secrets come from Key Vault through the managed identity. Nothing secret is written into this template.
var kvSecrets = [ { name: 'appinsights-conn', keyVaultUrl: appInsightsSecretUri, identity: identityId } ]

var appEnv = [
  { name: 'AZURE_CLIENT_ID', value: identityClientId }
  { name: 'COSMOS__ENDPOINT', value: cosmosEndpoint }
  { name: 'MODEL__ENDPOINT', value: modelEndpoint }
  { name: 'MODEL__DEPLOYMENT', value: modelDeploymentName }
  { name: 'TRIGGER__SWEP_C', value: triggerSwepC }
  { name: 'TRIGGER__SEVERE_C', value: triggerSevereC }
  { name: 'TRIGGER__NIGHTS', value: triggerNights }
  { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', secretRef: 'appinsights-conn' }
  { name: 'ASPNETCORE_URLS', value: 'http://+:8080' }
]

resource api 'Microsoft.App/containerApps@2024-03-01' = {
  name: 'ca-coldnight-api-${suffix}'
  location: location
  tags: union(tags, { 'azd-service-name': 'api' })
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${identityId}': {} } }
  properties: {
    managedEnvironmentId: env.id
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
        corsPolicy: { allowedOrigins: [ webOrigin, 'http://localhost:5099' ], allowedMethods: [ 'GET', 'POST', 'OPTIONS' ], allowedHeaders: [ '*' ] }
      }
      secrets: kvSecrets
      registries: [ { server: registryLoginServer, identity: identityId } ]
    }
    template: {
      containers: [ { name: 'api', image: apiImage, env: appEnv, resources: { cpu: json('0.5'), memory: '1Gi' } } ]
      scale: { minReplicas: 1, maxReplicas: 2 }
    }
  }
}

resource watch 'Microsoft.App/jobs@2024-03-01' = {
  name: 'caj-cn-watch-${suffix}'
  location: location
  tags: tags
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${identityId}': {} } }
  properties: {
    environmentId: env.id
    configuration: {
      triggerType: 'Schedule'
      scheduleTriggerConfig: { cronExpression: watchCron, parallelism: 1, replicaCompletionCount: 1 }
      replicaTimeout: 300
      replicaRetryLimit: 1
      secrets: kvSecrets
      registries: [ { server: registryLoginServer, identity: identityId } ]
    }
    template: {
      containers: [ { name: 'watch', image: apiImage, args: [ '--watch' ], env: appEnv, resources: { cpu: json('0.25'), memory: '0.5Gi' } } ]
    }
  }
}

output apiUrl string = 'https://${api.properties.configuration.ingress.fqdn}'
output apiName string = api.name
output jobName string = watch.name
