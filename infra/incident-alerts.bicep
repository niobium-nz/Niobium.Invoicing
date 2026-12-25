targetScope = 'resourceGroup'

@description('Existing deployment tier; no Service Bus resource is provisioned.')
@allowed([
  'test'
  'prod'
])
param environmentName string

@description('Explicit operator selection. Disabled by default; never called by ordinary application deploy.')
param enabled bool = false

@description('Disable only already-existing reviewed rules; absent rules must not be created by disable.')
param deployDeadletter bool = true
param deployStalled bool = true

var queueName = 'issueinvoicecommand'
var namespaceName = 'niobiuminvoicing-sb-${environmentName}'
var rulePrefix = 'niobiuminvoicing-invoice-command-${environmentName}'
var owner = 'niobium-invoicing-incident-alerts-v1'
var queueDimension = [
  {
    name: 'EntityName'
    operator: 'Include'
    values: [
      queueName
    ]
  }
]

resource broker 'Microsoft.ServiceBus/namespaces@2026-01-01' existing = {
  name: namespaceName
}

// Stateful alert instances remain in the tier's Azure Monitor. No action
// group, email, webhook, workflow dispatch or message replay is implied.
resource deadLetter 'Microsoft.Insights/metricAlerts@2018-03-01' = if (deployDeadletter) {
  name: '${rulePrefix}-deadletter'
  location: 'global'
  tags: {
    managedBy: owner
    environment: environmentName
  }
  properties: {
    description: 'Invoice command queue reports dead-lettered messages. Inspect aggregate incident evidence; do not replay blindly.'
    severity: 2
    enabled: enabled
    scopes: [
      broker.id
    ]
    evaluationFrequency: 'PT1M'
    windowSize: 'PT5M'
    autoMitigate: true
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          name: 'deadletter'
          criterionType: 'StaticThresholdCriterion'
          metricNamespace: 'Microsoft.ServiceBus/namespaces'
          metricName: 'DeadletteredMessages'
          operator: 'GreaterThan'
          threshold: 0
          timeAggregation: 'Maximum'
          dimensions: queueDimension
          skipMetricValidation: false
        }
      ]
    }
    actions: []
  }
}

resource stalled 'Microsoft.Insights/metricAlerts@2018-03-01' = if (deployStalled) {
  name: '${rulePrefix}-stalled'
  location: 'global'
  tags: {
    managedBy: owner
    environment: environmentName
  }
  properties: {
    description: 'Observed active queue backlog with no observed broker completions. A signal to investigate, not proof of a failed writer.'
    severity: 2
    enabled: enabled
    scopes: [
      broker.id
    ]
    evaluationFrequency: 'PT1M'
    windowSize: 'PT15M'
    autoMitigate: true
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          name: 'backlog'
          criterionType: 'StaticThresholdCriterion'
          metricNamespace: 'Microsoft.ServiceBus/namespaces'
          metricName: 'ActiveMessages'
          operator: 'GreaterThan'
          threshold: 0
          timeAggregation: 'Minimum'
          dimensions: queueDimension
          skipMetricValidation: false
        }
        {
          name: 'completion'
          criterionType: 'StaticThresholdCriterion'
          metricNamespace: 'Microsoft.ServiceBus/namespaces'
          metricName: 'CompleteMessage'
          operator: 'LessThanOrEqual'
          threshold: 0
          timeAggregation: 'Total'
          dimensions: queueDimension
          skipMetricValidation: false
        }
      ]
    }
    actions: []
  }
}

output ruleNames array = concat(
  deployDeadletter ? ['${rulePrefix}-deadletter'] : [],
  deployStalled ? ['${rulePrefix}-stalled'] : []
)
