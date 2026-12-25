// Inactive provisioning wrapper pins the existing tier's resource group.
// Does not accept a caller-selected resource group or storage account.
targetScope = 'subscription'
@allowed([
  'test'
  'prod'
])
param environmentName string

module reader 'private-invoice-incident-reader.bicep' = {
  name: 'invoicing-private-incident-reader-${environmentName}'
  scope: resourceGroup('rg-niobium-invoicing-${environmentName}')
  params: {
    environmentName: environmentName
  }
}
output clientId string = reader.outputs.clientId
output tenantId string = reader.outputs.tenantId
output subscriptionId string = reader.outputs.subscriptionId

