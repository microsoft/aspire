@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

param my_project_outputs_id string

param my_project_outputs_principalid string

resource cosmos 'Microsoft.DocumentDB/databaseAccounts@2024-08-15' existing = {
  name: 'existing-cosmos'
}

resource cosmos_CosmosDBOperator 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(cosmos.id, my_project_outputs_id, subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '230815da-be43-4aae-9cb4-875f7bd000aa'))
  properties: {
    principalId: my_project_outputs_principalid
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '230815da-be43-4aae-9cb4-875f7bd000aa')
    principalType: 'ServicePrincipal'
  }
  scope: cosmos
}