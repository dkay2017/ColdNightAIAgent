param location string
param tags object
param suffix string

resource id 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'id-coldnight-${suffix}'
  location: location
  tags: tags
}

output id string = id.id
output principalId string = id.properties.principalId
output clientId string = id.properties.clientId
