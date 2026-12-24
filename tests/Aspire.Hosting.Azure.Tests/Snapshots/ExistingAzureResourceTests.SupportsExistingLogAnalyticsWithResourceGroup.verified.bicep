@description('The location for the resource(s) to be deployed.')
#disable-next-line no-unused-params
param location string = resourceGroup().location

param existingResourceName string

resource logAnalytics 'Microsoft.OperationalInsights/workspaces@2025-02-01' existing = {
  name: existingResourceName
}

output logAnalyticsWorkspaceId string = logAnalytics.id

output name string = logAnalytics.name