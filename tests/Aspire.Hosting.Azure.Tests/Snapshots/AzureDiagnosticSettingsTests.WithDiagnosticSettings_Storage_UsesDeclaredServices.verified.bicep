@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

param logs_outputs_loganalyticsworkspaceid string

resource storage 'Microsoft.Storage/storageAccounts@2026-06-01' = {
  name: take('storage${uniqueString(resourceGroup().id)}', 24)
  tags: {
    'aspire-resource-name': 'storage'
  }
  location: location
  properties: {
    isHnsEnabled: false
    minimumTlsVersion: 'TLS1_2'
    allowSharedKeyAccess: false
    accessTier: 'Hot'
    networkAcls: {
      defaultAction: 'Allow'
    }
  }
  sku: {
    name: 'Standard_GRS'
  }
  kind: 'StorageV2'
}

resource blobs 'Microsoft.Storage/storageAccounts/blobServices@2026-06-01' = {
  name: 'default'
  parent: storage
}

resource images 'Microsoft.Storage/storageAccounts/blobServices/containers@2026-06-01' = {
  name: 'images'
  parent: blobs
}

resource queues 'Microsoft.Storage/storageAccounts/queueServices@2026-06-01' = {
  name: 'default'
  parent: storage
}

resource orders 'Microsoft.Storage/storageAccounts/queueServices/queues@2026-06-01' = {
  name: 'orders'
  parent: queues
}

resource tables 'Microsoft.Storage/storageAccounts/tableServices@2026-06-01' existing = {
  name: 'default'
  parent: storage
}

resource files 'Microsoft.Storage/storageAccounts/fileServices@2026-06-01' existing = {
  name: 'default'
  parent: storage
}

resource storage_logs_diagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'logs-diagnostics'
  properties: {
    metrics: [
      {
        category: 'Transaction'
        enabled: true
      }
    ]
    workspaceId: logs_outputs_loganalyticsworkspaceid
  }
  scope: storage
}

resource blobs_logs_diagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'logs-diagnostics'
  properties: {
    metrics: [
      {
        category: 'Transaction'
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
  scope: blobs
}

resource queues_logs_diagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'logs-diagnostics'
  properties: {
    metrics: [
      {
        category: 'Transaction'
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
  scope: queues
}

resource tables_logs_diagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'logs-diagnostics'
  properties: {
    metrics: [
      {
        category: 'Transaction'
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
  scope: tables
}

resource files_logs_diagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'logs-diagnostics'
  properties: {
    metrics: [
      {
        category: 'Transaction'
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
  scope: files
}

output blobEndpoint string = storage.properties.primaryEndpoints.blob

output dataLakeEndpoint string = storage.properties.primaryEndpoints.dfs

output queueEndpoint string = storage.properties.primaryEndpoints.queue

output tableEndpoint string = storage.properties.primaryEndpoints.table

output name string = storage.name

output id string = storage.id