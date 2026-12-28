using 'main.bicep'

// Missing or unregistered environments must not silently inherit any cloud Profile service.
var targetEnvironment = readEnvironmentVariable('AZURE_ENV_NAME')
var profileOrigins = loadJsonContent('../src/Niobium.Invoicing.Server/profile-environments.json')
var verificationPresentation = loadJsonContent('verification-presentation.json')
var usesNotificationDestinations = targetEnvironment == 'test' || targetEnvironment == 'prod'

param environmentName = targetEnvironment
param profileServiceHost = string(profileOrigins[targetEnvironment])
param verificationPresentationHint = verificationPresentation[targetEnvironment]
param notificationReceiptResourceGroup = usesNotificationDestinations ? 'rg-niobium-notify-${targetEnvironment}' : ''
param enableNotificationSubmissionFailures = usesNotificationDestinations
// A disabled authority can still have unexpired browser transactions from the previous release.
param maintainMcpOAuthTransactions = true
param appShortName = readEnvironmentVariable('APP_SHORT_NAME', 'niobiuminvoicing')
param customDomainName = readEnvironmentVariable('CUSTOM_DOMAIN_NAME', '')
param serviceBusQueueNames = readEnvironmentVariable('SERVICE_BUS_QUEUE_NAMES', 'issueinvoicecommand')
param storageTableNames = readEnvironmentVariable('STORAGE_TABLE_NAMES', 'Invoice,InvoiceItem,Billee,Billable,InvoiceRevision,InvoiceRevisionPart,InvoicePayment,InvoicePaymentPosting,InvoicePaymentIndex,InvoiceNotificationDelivery')
param isInteractiveDeployer = bool(readEnvironmentVariable('IS_INTERACTIVE_DEPLOYER', 'true'))
