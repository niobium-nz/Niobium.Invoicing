// Deploy only from the reviewed TEST job, in Identity's TEST resource group.
// Azure Table RBAC is table-wide. The harness uses point reads for its own random Login keys.
targetScope = 'resourceGroup'

resource dataAccount 'Microsoft.Storage/storageAccounts@2025-06-01' existing = {
  name: 'niobiumidentitystdtest'
}

resource tables 'Microsoft.Storage/storageAccounts/tableServices@2025-06-01' existing = {
  parent: dataAccount
  name: 'default'
}

resource login 'Microsoft.Storage/storageAccounts/tableServices/tables@2025-06-01' existing = {
  parent: tables
  name: 'Login'
}

var readerRole = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '76199698-9eea-4c19-bc75-cec21354c6b6') // Storage Table Data Reader
var principalId = deployer().objectId

resource loginReader 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (resourceGroup().name == 'rg-niobium-identity-test') {
  name: guid(login.id, principalId, readerRole)
  scope: login
  properties: {
    roleDefinitionId: readerRole
    principalId: principalId
    principalType: 'ServicePrincipal'
  }
}
