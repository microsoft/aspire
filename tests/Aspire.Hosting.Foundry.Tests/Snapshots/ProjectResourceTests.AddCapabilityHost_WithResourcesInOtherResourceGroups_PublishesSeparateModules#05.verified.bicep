@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

param my_project_caphost_outputs_projectid string

param my_project_outputs_principalid string

resource cosmos 'Microsoft.DocumentDB/databaseAccounts@2024-08-15' existing = {
  name: 'existing-cosmos'
}

resource cosmos_DataContributor 'Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments@2024-08-15' = {
  properties: {
    principalId: my_project_outputs_principalid
    roleDefinitionId: '${cosmos.id}/sqlRoleDefinitions/00000000-0000-0000-0000-000000000002'
    scope: '${cosmos.id}/dbs/enterprise_memory'
  }
  parent: cosmos
  name: guid(cosmos.id, my_project_caphost_outputs_projectid, '${cosmos.id}/sqlRoleDefinitions/00000000-0000-0000-0000-000000000002')
}