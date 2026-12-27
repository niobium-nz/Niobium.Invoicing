using 'main.bicep'

// Missing or unregistered environments must not silently inherit any cloud Profile service.
var targetEnvironment = readEnvironmentVariable('AZURE_ENV_NAME')
var profileOrigins = loadJsonContent('../src/Niobium.Invoicing.Server/profile-environments.json')
var usesNotificationDestinations = targetEnvironment == 'test' || targetEnvironment == 'prod'

param environmentName = targetEnvironment
param profileServiceHost = string(profileOrigins[targetEnvironment])
param notificationReceiptResourceGroup = usesNotificationDestinations ? 'rg-niobium-notify-${targetEnvironment}' : ''
param enableNotificationSubmissionFailures = usesNotificationDestinations
// A disabled authority can still have unexpired browser transactions from the previous release.
param maintainMcpOAuthTransactions = true
param appShortName = readEnvironmentVariable('APP_SHORT_NAME', 'niobiuminvoicing')
param customDomainName = readEnvironmentVariable('CUSTOM_DOMAIN_NAME', '')
param serviceBusQueueNames = readEnvironmentVariable('SERVICE_BUS_QUEUE_NAMES', 'issueinvoicecommand')
param storageTableNames = readEnvironmentVariable('STORAGE_TABLE_NAMES', 'Invoice,InvoiceItem,Billee,Billable,InvoiceRevision,InvoiceRevisionPart,InvoicePayment,InvoicePaymentPosting,InvoicePaymentIndex,InvoiceNotificationDelivery')
param isInteractiveDeployer = bool(readEnvironmentVariable('IS_INTERACTIVE_DEPLOYER', 'true'))

// A selected Azd environment can shadow process values. Each compilation must
// agree with the publisher's independent, one-use selection, including false.
var selectedLayout = readEnvironmentVariable('USE_BILLER_SCOPED_ITEMS_FOR_NEW_INVOICES')
var reviewedLayout = loadTextContent('./.reviewed-item-layout')
param useBillerScopedItemsForNewInvoices = (reviewedLayout == '${targetEnvironment}:${selectedLayout}' && (selectedLayout == 'true' || selectedLayout == 'false'))
  ? selectedLayout == 'true'
  : fail('Ordinary invoice item placement differs from the reviewed selection.')
