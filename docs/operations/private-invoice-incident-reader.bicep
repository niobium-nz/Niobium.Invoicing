// Inactive one-time provisioning source for the private diagnostic workload.
// Invoke only through the separately reviewed, exact-tier provisioning workflow.
targetScope = 'resourceGroup'

@allowed([
  'test'
  'prod'
])
param environmentName string

var readerRole = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '76199698-9eea-4c19-bc75-cec21354c6b6')
var tableNames = [
  'Invoice'
  'InvoiceIssueOperation'
  'BillerInvoiceItem'
  'InvoiceNotificationDelivery'
]

resource reader 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'niobiuminvoicing-incident-reader-${environmentName}'
  location: resourceGroup().location
}

resource trust 'Microsoft.ManagedIdentity/userAssignedIdentities/federatedIdentityCredentials@2023-01-31' = {
  name: 'github-private-incident-${environmentName}'
  parent: reader
  properties: {
    issuer: 'https://token.actions.githubusercontent.com'
    audiences: [
      'api://AzureADTokenExchange'
    ]
    subject: 'repo:niobium-nz/Niobium.Invoicing.Operations:environment:${environmentName}'
  }
}

resource account 'Microsoft.Storage/storageAccounts@2023-05-01' existing = {
  name: 'niobiuminvoicingstd${environmentName}'
}
resource tableService 'Microsoft.Storage/storageAccounts/tableServices@2023-05-01' existing = {
  name: 'default'
  parent: account
}
resource tables 'Microsoft.Storage/storageAccounts/tableServices/tables@2023-05-01' existing = [for name in tableNames: {
  name: name
  parent: tableService
}]

resource tableReaders 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for (name, index) in tableNames: {
  name: guid(tables[index].id, reader.id, readerRole)
  scope: tables[index]
  properties: {
    principalId: reader.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: readerRole
  }
}]

output clientId string = reader.properties.clientId
output tenantId string = subscription().tenantId
output subscriptionId string = subscription().subscriptionId

