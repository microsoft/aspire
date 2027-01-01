@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

param logs_outputs_loganalyticsworkspaceid string

param audit_outputs_loganalyticsworkspaceid string

resource kv 'Microsoft.KeyVault/vaults@2024-11-01' = {
  name: take('kv-${uniqueString(resourceGroup().id)}', 24)
  location: location
  properties: {
    tenantId: tenant().tenantId
    sku: {
      family: 'A'
      name: 'standard'
    }
    enableRbacAuthorization: true
  }
  tags: {
    'aspire-resource-name': 'kv'
  }
}

resource kv_logs_diagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'logs-diagnostics'
  properties: {
    metrics: [
      {
        category: 'AllMetrics'
        enabled: true
      }
    ]
    logs: [
      {
        categoryGroup: 'allLogs'
        enabled: true
      }
    ]
    workspaceId: logs_outputs_loganalyticsworkspaceid
  }
  scope: kv
}

resource kv_audit 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'audit'
  properties: {
    logs: [
      {
        categoryGroup: 'audit'
        enabled: true
      }
    ]
    workspaceId: audit_outputs_loganalyticsworkspaceid
  }
  scope: kv
}

output vaultUri string = kv.properties.vaultUri

output name string = kv.name

output id string = kv.id