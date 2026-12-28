targetScope = 'resourceGroup'

@allowed(['test', 'prod'])
@description('Supported cloud deployment environment; local emulators do not provision Azure.')
param environmentName string

@description('Short name used as a prefix for Azure resources. Keep it globally unique where required.')
param appShortName string

@description('App settings to project into the container app environment.')
param appSettings array = []

@description('Optional compatibility assertion for the environment-owned Profile origin. It cannot override the origin.')
param profileServiceHost string = ''

@allowed(['', 'operator-assisted', 'check-mailbox'])
@description('Nonsecret display-only verification guidance from the reviewed deployment presentation descriptor.')
param verificationPresentationHint string = ''

@description('Automatically set by azd. True if the app already exists.')
param appExists bool = false

@description('Custom domain name bind to the container app.')
param customDomainName string = ''

@description('Name of the Queues, separated by comma.')
param serviceBusQueueNames string = ''

@description('Resource group that owns the configured Notification receipt destination.')
param notificationReceiptResourceGroup string = ''

@description('Enable the listener after Notification has provisioned the invoice submission failure queue.')
param enableNotificationSubmissionFailures bool = false

@description('Names of storage tables, separated by comma.')
param storageTableNames string = ''

@description('Continue expiring stored MCP transactions while the OAuth authority is off.')
param maintainMcpOAuthTransactions bool = false

@description('Id of the user identity to be used for testing and debugging. This is not required in production. Leave empty if not needed. Can optionally use deployer().objectId if manually deployed')
param userIdentityPrincipalId string = ''

@description('Indicates whether the deployment is interactive.')
param isInteractiveDeployer bool = true

var location = resourceGroup().location
var abbrs = loadJsonContent('./abbreviations.json')

// User assigned managed identity to be used by the function app to reach storage and other dependencies
// Assign specific roles to this identity in the RBAC module
var sharedManagedIdentityName = '${appShortName}-${abbrs.managedIdentityUserAssignedIdentities}${environmentName}'
module sharedManagedIdentity 'br/public:avm/res/managed-identity/user-assigned-identity:0.6.0' = {
  params: {
    name: sharedManagedIdentityName
    location: location
  }
}

var serviceBusNamespaceName = '${appShortName}-${abbrs.serviceBusNamespaces}${environmentName}'
module serviceBus 'service-bus.bicep' = {
  params: {
    serviceBusNamespaceName: serviceBusNamespaceName
    serviceBusQueueNames: empty(serviceBusQueueNames) ? [] : split(serviceBusQueueNames, ',')
  }
}
var serviceBusSettings = [ 
    { 
        name: 'AzureWebJobsServiceBus__fullyQualifiedNamespace'
        value: serviceBus.outputs.fullyQualifiedNamespace
    }
    { 
        name: 'AzureWebJobsServiceBus__credential'
        value: 'managedidentity'
    }
    { 
        name: 'AzureWebJobsServiceBus__clientId'
        value: sharedManagedIdentity.outputs.clientId
    }
]

var useNotificationDeliveryQueue = !empty(notificationReceiptResourceGroup)
var useNotificationFailureQueue = useNotificationDeliveryQueue && enableNotificationSubmissionFailures
var notificationNamespaceSettings = filter(appSettings, setting => toLower(setting.name) == 'notificationqueueoptions__fullyqualifiednamespace')
var notificationNamespaceName = empty(notificationNamespaceSettings) ? '' : first(split(string(notificationNamespaceSettings[0].value), '.'))

module notificationReceiptReceiver 'receipt-reader.bicep' = if (useNotificationDeliveryQueue) {
  name: 'invoicing-receipt-receiver'
  scope: resourceGroup(notificationReceiptResourceGroup)
  params: {
    serviceBusNamespaceName: notificationNamespaceName
    queueName: 'notificationdeliveryevent-invoicing'
    principalId: sharedManagedIdentity.outputs.principalId
  }
}

module notificationFailureReceiver 'receipt-reader.bicep' = if (useNotificationFailureQueue) {
  name: 'invoicing-submission-failure-receiver'
  scope: resourceGroup(notificationReceiptResourceGroup)
  params: {
    serviceBusNamespaceName: notificationNamespaceName
    queueName: 'notificationsubmissionfailureevent-invoicing'
    principalId: sharedManagedIdentity.outputs.principalId
  }
}

var notificationReceiptSettings = useNotificationDeliveryQueue ? [
  {
    name: 'NotificationQueueOptions__credential'
    value: 'managedidentity'
  }
  {
    name: 'NotificationQueueOptions__clientId'
    value: sharedManagedIdentity.outputs.clientId
  }
] : [
  {
    name: 'AzureWebJobs.InvoiceNotificationDeliveryConsumer.Disabled'
    value: 'true'
  }
]

var notificationFailureSettings = useNotificationFailureQueue ? [] : [
  {
    name: 'AzureWebJobs.InvoiceNotificationFailureConsumer.Disabled'
    value: 'true'
  }
]

var testRecipientLinkSettings = environmentName == 'test' ? [
  {
    name: 'KV_BILLINGOPTIONS__RECIPIENTLINKSIGNINGSECRETS__1'
    value: ''
  }
  {
    name: 'BILLINGOPTIONS__MANAGEDRECIPIENTLINKSENABLED'
    value: 'true'
  }
] : []

var publicBillingEndpointSettings = environmentName == 'test' && !empty(customDomainName) ? [
  {
    name: 'BILLINGOPTIONS__GETINVOICEENDPOINT'
    value: 'https://${customDomainName}'
  }
] : []

var invoiceMcpOAuthEnablement = filter(appSettings, setting =>
  replace(toLower(setting.name), '__', ':') == 'invoicemcpoauthoptions:enabled')
var invoiceMcpOAuthEnabled = length(invoiceMcpOAuthEnablement) == 1
  ? toLower(trim(string(first(invoiceMcpOAuthEnablement).value))) == 'true'
  : false
var invoiceMcpOAuthCleanupEnabled = invoiceMcpOAuthEnabled || maintainMcpOAuthTransactions
var invoiceMcpOAuthSettings = [
  {
    name: 'INVOICEMCPOAUTHOPTIONS__ENABLED'
    value: invoiceMcpOAuthEnabled ? 'true' : 'false'
  }
  {
    name: 'INVOICEMCPOAUTHOPTIONS__CLEANUPENABLED'
    value: invoiceMcpOAuthCleanupEnabled ? 'true' : 'false'
  }
  {
    name: 'AzureWebJobs.InvoiceMcpOAuthCleanup.Disabled'
    value: invoiceMcpOAuthCleanupEnabled ? 'false' : 'true'
  }
  {
    name: 'AzureWebJobs_InvoiceMcpOAuthCleanup_Disabled'
    value: invoiceMcpOAuthCleanupEnabled ? 'false' : 'true'
  }
]

var dataStorageAccountName = replace('${appShortName}-${abbrs.storageStorageAccounts}d${environmentName}', '-', '')
var configuredStorageTables = filter(split(storageTableNames, ','), tableName =>
  !empty(tableName) && !contains(['invoicedraft', 'billeedisablement', 'invoiceissueoperation', 'billerinvoiceitem', 'billerhome', 'invoicevisuallink'], toLower(tableName)))
var invoiceMcpOAuthTables = invoiceMcpOAuthCleanupEnabled && !contains(map(configuredStorageTables, tableName => toLower(tableName)), 'oauthtransaction')
  ? ['OAuthTransaction']
  : []
module dataStorageAccount 'br/public:avm/res/storage/storage-account:0.32.0' = {
  params: {
    name: dataStorageAccountName
    skuName: 'Standard_LRS'
    kind: 'StorageV2'
    publicNetworkAccess: 'Enabled'
    networkAcls: {
      defaultAction: 'Allow'
    }
    blobServices: {
      corsRules: [
        {
          allowedOrigins: ['*']
          allowedMethods: ['GET', 'POST', 'PUT', 'PATCH', 'DELETE', 'HEAD', 'MERGE', 'OPTIONS']
          maxAgeInSeconds: 0
          exposedHeaders: ['*']
          allowedHeaders: ['*']
        }
      ]
    }
    tableServices: {
      tables: [for tableName in concat(configuredStorageTables, ['InvoiceDraft', 'BilleeDisablement', 'InvoiceIssueOperation', 'BillerInvoiceItem', 'BillerHome', 'InvoiceVisualLink'], invoiceMcpOAuthTables): { name: tableName }]
      corsRules: [
        {
          allowedOrigins: ['*']
          allowedMethods: ['GET', 'POST', 'PUT', 'DELETE', 'HEAD', 'MERGE', 'OPTIONS']
          maxAgeInSeconds: 0
          exposedHeaders: ['*']
          allowedHeaders: ['*']
        }
      ]
    }
  }
}
var storageSettings = [ 
    { 
        name: 'AzureWebJobsStorage__blobServiceUri'
        value: dataStorageAccount.outputs.serviceEndpoints.blob
    }
    { 
        name: 'AzureWebJobsStorage__tableServiceUri'
        value: dataStorageAccount.outputs.serviceEndpoints.table
    }
    { 
        name: 'AzureWebJobsStorage__credential'
        value: 'managedidentity'
    }
    { 
        name: 'AzureWebJobsStorage__clientId'
        value: sharedManagedIdentity.outputs.clientId
    }
]

var scopedItemPilotSetting = 'BillingOptions__UseBillerScopedItemsForNewInvoices'
var scopedItemPilotSettings = [
  {
    name: scopedItemPilotSetting
    value: environmentName == 'test' ? 'true' : 'false'
  }
]
// Both the worker and the infrastructure use this same reviewed map. A raw workflow
// setting is not authoritative. The former workflow supplied one; the exchange workflow omits it in TEST.
var profileOrigins = loadJsonContent('../src/Niobium.Invoicing.Server/profile-environments.json')
var requiredProfileOrigin = string(profileOrigins[environmentName])
var effectiveProfileOrigin = empty(profileServiceHost) || profileServiceHost == requiredProfileOrigin
  ? requiredProfileOrigin
  : fail('Identity Profile origin must match the target environment.')
var profileSettings = [
  {
    name: 'INVOICING_DEPLOYMENT_ENVIRONMENT'
    value: environmentName
  }
  {
    name: 'ProfileOptions__ProfileServiceHost'
    value: effectiveProfileOrigin
  }
]
// Preserve #79's TEST workload identity selection. Do not change PROD's existing identity selection.
var testProfileWorkloadSettings = environmentName == 'test' ? [
  {
    name: 'AZURE_CLIENT_ID'
    value: sharedManagedIdentity.outputs.clientId
  }
] : []
var verificationPresentationSettings = [
  {
    name: 'InvoiceVerificationPresentation__Hint'
    value: verificationPresentationHint
  }
]
var deploymentSettings = concat(concat(scopedItemPilotSettings, testRecipientLinkSettings, publicBillingEndpointSettings, invoiceMcpOAuthSettings, profileSettings, testProfileWorkloadSettings), verificationPresentationSettings)
var normalizedDeploymentSettingNames = map(deploymentSettings, setting => replace(toLower(setting.name), '__', ':'))
var reservedDeploymentSettingNames = flatten(map(normalizedDeploymentSettingNames, settingName => [
  settingName
  startsWith(settingName, 'kv_') ? substring(settingName, 3) : 'kv_${settingName}'
]))
var callerAppSettings = filter(appSettings, setting =>
  !contains(reservedDeploymentSettingNames, replace(toLower(setting.name), '__', ':')))

module app 'function-app.bicep' = {
  dependsOn: [
    notificationReceiptReceiver
    notificationFailureReceiver
  ]
  params: {
    appShortName: appShortName
    // Request binding also allocates in the Functions host before Core validation.
    // Keep HTTP concurrency explicit when choosing the application's memory tier.
    instanceMemoryMB: 2048
    httpPerInstanceConcurrency: 2
    userAssignedManagedIdentityName: sharedManagedIdentityName
    environmentName: environmentName
    appSettings: concat(
      callerAppSettings,
      serviceBusSettings,
      notificationReceiptSettings,
      notificationFailureSettings,
      storageSettings,
      deploymentSettings
    )
    customDomainName: customDomainName
    userIdentityPrincipalId: userIdentityPrincipalId
    isInteractiveDeployer: isInteractiveDeployer
  }
}

module rbac 'rbac.bicep' = {
  params: {
    userIdentityPrincipalId: userIdentityPrincipalId
    managedIdentityPrincipalId: sharedManagedIdentity.outputs.principalId
    storageAccountNames: [dataStorageAccountName]
    serviceBusNamespaceNames: [serviceBusNamespaceName]
  }
}

output functionAppName string = app.outputs.functionAppName
output dataStorageAccountName string = dataStorageAccount.outputs.name
output appInsightsName string = app.outputs.appInsightsName
output keyVaultName string = app.outputs.keyVaultName
