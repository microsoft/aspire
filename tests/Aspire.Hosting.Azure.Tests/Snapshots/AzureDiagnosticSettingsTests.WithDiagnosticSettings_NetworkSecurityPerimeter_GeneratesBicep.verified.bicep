@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

param logs_outputs_loganalyticsworkspaceid string

resource nsp 'Microsoft.Network/networkSecurityPerimeters@2025-05-01' = {
  name: take('nsp${uniqueString(resourceGroup().id)}', 24)
  location: location
  tags: {
    'aspire-resource-name': 'nsp'
  }
}

resource nsp_profile 'Microsoft.Network/networkSecurityPerimeters/profiles@2025-05-01' = {
  name: 'defaultProfile'
  parent: nsp
}

resource nsp_nsp_access_logs 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'nsp-access-logs'
  properties: {
    logs: [
      {
        categoryGroup: 'allLogs'
        enabled: true
      }
    ]
    workspaceId: logs_outputs_loganalyticsworkspaceid
  }
  scope: nsp
}

output id string = nsp.id

output name string = nsp.name