@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

param account_outputs_name string

param storage_outputs_name string

param storage_outputs_blobendpoint string

param cosmos_outputs_connectionstring string

param search_name string

param search_rg string

resource account 'Microsoft.CognitiveServices/accounts@2025-09-01' existing = {
  name: account_outputs_name
}

resource my_project 'Microsoft.CognitiveServices/accounts/projects@2025-09-01' existing = {
  name: 'my-project'
  parent: account
}

resource storage 'Microsoft.Storage/storageAccounts@2026-06-01' existing = {
  name: storage_outputs_name
}

resource my_project_storage_conn 'Microsoft.CognitiveServices/accounts/projects/connections@2026-03-01' = {
  name: 'my-project-${storage_outputs_name}'
  properties: {
    metadata: {
      ApiType: 'Azure'
      ResourceId: storage.id
      location: storage.location
    }
    target: storage_outputs_blobendpoint
    authType: 'AAD'
    category: 'AzureStorageAccount'
  }
  parent: my_project
}

resource storage_StorageBlobDataContributor 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(storage.id, my_project.id, subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'ba92f5b4-2d11-453d-a403-e96b0029c9fe'))
  properties: {
    principalId: my_project.identity.principalId
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'ba92f5b4-2d11-453d-a403-e96b0029c9fe')
    principalType: 'ServicePrincipal'
  }
  scope: storage
}

resource cosmos 'Microsoft.DocumentDB/databaseAccounts@2024-08-15' existing = {
  name: 'existing-cosmos'
  scope: resourceGroup('cosmos-rg')
}

resource my_project_cosmosdb_conn 'Microsoft.CognitiveServices/accounts/projects/connections@2026-03-01' = {
  name: 'my-project-${cosmos.name}'
  properties: {
    category: 'CosmosDb'
    metadata: {
      ApiType: 'Azure'
      ResourceId: cosmos.id
      location: cosmos.location
    }
    target: cosmos_outputs_connectionstring
    authType: 'AAD'
  }
  parent: my_project
}

resource search 'Microsoft.Search/searchServices@2023-11-01' existing = {
  name: search_name
  scope: resourceGroup(search_rg)
}

resource my_project_search_conn 'Microsoft.CognitiveServices/accounts/projects/connections@2026-03-01' = {
  name: 'my-project-${search.name}'
  properties: {
    category: 'CognitiveSearch'
    metadata: {
      ApiType: 'Azure'
      ResourceId: search.id
      location: search.location
    }
    target: 'https://${search.name}.search.windows.net'
    authType: 'AAD'
  }
  parent: my_project
}

resource my_project_aoai_conn 'Microsoft.CognitiveServices/accounts/projects/connections@2026-03-01' = {
  name: 'my-project-${account_outputs_name}'
  properties: {
    category: 'AzureOpenAI'
    metadata: {
      ApiType: 'Azure'
      ResourceId: account.id
      location: account.location
    }
    target: account.properties.endpoint
    authType: 'AAD'
  }
  parent: my_project
}

resource account_CognitiveServicesOpenAIUser 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(account.id, my_project.id, subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '5e0bd9bd-7b93-4f28-af87-19fc36ad61bd'))
  properties: {
    principalId: my_project.identity.principalId
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '5e0bd9bd-7b93-4f28-af87-19fc36ad61bd')
    principalType: 'ServicePrincipal'
  }
  scope: account
}

resource my_project_caphost 'Microsoft.CognitiveServices/accounts/projects/capabilityHosts@2025-10-01-preview' = {
  name: 'my-project-ch'
  properties: {
    aiServicesConnections: [
      'my-project-${account_outputs_name}'
    ]
    capabilityHostKind: 'Agents'
    storageConnections: [
      'my-project-${storage_outputs_name}'
    ]
    threadStorageConnections: [
      'my-project-${cosmos.name}'
    ]
    vectorStoreConnections: [
      'my-project-${search.name}'
    ]
    enablePublicHostingEnvironment: true
  }
  parent: my_project
  dependsOn: [
    my_project_storage_conn
    storage
    storage_StorageBlobDataContributor
    my_project_cosmosdb_conn
    cosmos
    my_project_search_conn
    search
    my_project_aoai_conn
    account
    account_CognitiveServicesOpenAIUser
  ]
}

output projectId string = my_project.id