@description('The location for the resource(s) to be deployed.')
#disable-next-line no-unused-params
param location string = resourceGroup().location

param storage_name string

param principalId string

resource storage 'Microsoft.Storage/storageAccounts@2026-06-01' existing = {
  name: storage_name
}

resource storage_StorageBlobDataReader 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(storage.id, principalId, subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '2a2b9908-6ea1-4ae2-8e65-a410df84e7d1'))
  properties: {
    principalId: principalId
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '2a2b9908-6ea1-4ae2-8e65-a410df84e7d1')
    principalType: 'ServicePrincipal'
  }
  scope: storage
}