using 'main.bicep'

var targetEnvironment = readEnvironmentVariable('AZURE_ENV_NAME', 'dev')
var usesNotificationDestinations = targetEnvironment == 'test' || targetEnvironment == 'prod'

param environmentName = targetEnvironment
param profileServiceHost = targetEnvironment == 'test' ? 'https://test.api.identity.niobium.co.nz' : ''
param notificationReceiptResourceGroup = usesNotificationDestinations ? 'rg-niobium-notify-${targetEnvironment}' : ''
param enableNotificationSubmissionFailures = usesNotificationDestinations
param appShortName = readEnvironmentVariable('APP_SHORT_NAME', 'niobiuminvoicing')
param customDomainName = readEnvironmentVariable('CUSTOM_DOMAIN_NAME', '')
param serviceBusQueueNames = readEnvironmentVariable('SERVICE_BUS_QUEUE_NAMES', 'issueinvoicecommand')
param storageTableNames = readEnvironmentVariable('STORAGE_TABLE_NAMES', 'Invoice,InvoiceItem,Billee,Billable,InvoiceRevision,InvoiceRevisionPart,InvoicePayment,InvoicePaymentPosting,InvoicePaymentIndex,InvoiceNotificationDelivery')
param isInteractiveDeployer = bool(readEnvironmentVariable('IS_INTERACTIVE_DEPLOYER', 'true'))
