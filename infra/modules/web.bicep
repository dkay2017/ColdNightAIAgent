param location string
param tags object
param suffix string
@allowed([ 'Free', 'Standard' ])
param sku string = 'Standard'

resource swa 'Microsoft.Web/staticSites@2023-12-01' = {
  name: 'swa-coldnight-${suffix}'
  location: location
  tags: union(tags, { 'azd-service-name': 'web' })
  sku: { name: sku, tier: sku }
  properties: {}
}

output defaultHostname string = swa.properties.defaultHostname
