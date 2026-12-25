@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

param tags object = { }

param userPrincipalId string = ''

param account_outputs_name string

param storage_outputs_name string

param storage_outputs_blobendpoint string

param cosmos_outputs_name string

param cosmos_outputs_connectionstring string

param search_outputs_name string

resource account 'Microsoft.CognitiveServices/accounts@2025-09-01' existing = {
  name: account_outputs_name
}

resource my_project 'Microsoft.CognitiveServices/accounts/projects@2025-09-01' = {
  name: 'my-project'
  location: location
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    displayName: 'my-project'
  }
  tags: {
    'aspire-resource-name': 'my-project'
  }
  parent: account
}

resource my_project_ai 'Microsoft.Insights/components@2020-02-02' = {
  name: 'my-project-ai'
  kind: 'web'
  location: location
  properties: {
    Application_Type: 'web'
  }
  tags: tags
}

resource my_project_ai_MonitoringMetricsPublisher 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(my_project_ai.id, my_project.id, subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '3913510d-42f4-4e42-8a64-420c390055eb'))
  properties: {
    principalId: my_project.identity.principalId
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '3913510d-42f4-4e42-8a64-420c390055eb')
    principalType: 'ServicePrincipal'
  }
  scope: my_project_ai
}

resource my_project_ai_conn 'Microsoft.CognitiveServices/accounts/projects/connections@2026-03-01' = {
  name: 'my-project-ai-conn'
  properties: {
    isSharedToAll: false
    metadata: {
      ApiType: 'Azure'
      ResourceId: my_project_ai.id
      location: my_project_ai.location
    }
    target: my_project_ai.id
    authType: 'ApiKey'
    credentials: {
      key: my_project_ai.properties.ConnectionString
    }
    category: 'AppInsights'
  }
  parent: my_project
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
  name: cosmos_outputs_name
}

resource my_project_cosmosdb_conn 'Microsoft.CognitiveServices/accounts/projects/connections@2026-03-01' = {
  name: 'my-project-${cosmos_outputs_name}'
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

resource cosmos_CosmosDBOperator 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(cosmos.id, my_project.id, subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '230815da-be43-4aae-9cb4-875f7bd000aa'))
  properties: {
    principalId: my_project.identity.principalId
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '230815da-be43-4aae-9cb4-875f7bd000aa')
    principalType: 'ServicePrincipal'
  }
  scope: cosmos
}

resource search 'Microsoft.Search/searchServices@2023-11-01' existing = {
  name: search_outputs_name
}

resource my_project_search_conn 'Microsoft.CognitiveServices/accounts/projects/connections@2026-03-01' = {
  name: 'my-project-${search_outputs_name}'
  properties: {
    category: 'CognitiveSearch'
    metadata: {
      ApiType: 'Azure'
      ResourceId: search.id
      location: search.location
    }
    target: 'https://${search_outputs_name}.search.windows.net'
    authType: 'AAD'
  }
  parent: my_project
}

resource search_SearchServiceContributor 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(search.id, my_project.id, subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '7ca78c08-252a-4471-8644-bb5ff32d4ba0'))
  properties: {
    principalId: my_project.identity.principalId
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '7ca78c08-252a-4471-8644-bb5ff32d4ba0')
    principalType: 'ServicePrincipal'
  }
  scope: search
}

resource search_SearchIndexDataContributor 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(search.id, my_project.id, subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '8ebe5a00-799e-43f5-93ac-243d3dce84a7'))
  properties: {
    principalId: my_project.identity.principalId
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '8ebe5a00-799e-43f5-93ac-243d3dce84a7')
    principalType: 'ServicePrincipal'
  }
  scope: search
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
      'my-project-${cosmos_outputs_name}'
    ]
    vectorStoreConnections: [
      'my-project-${search_outputs_name}'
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
    cosmos_CosmosDBOperator
    my_project_search_conn
    search
    search_SearchServiceContributor
    search_SearchIndexDataContributor
    my_project_aoai_conn
    account
    account_CognitiveServicesOpenAIUser
  ]
}

resource cosmos_DataContributor 'Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments@2024-08-15' = {
  properties: {
    principalId: my_project.identity.principalId
    roleDefinitionId: '${cosmos.id}/sqlRoleDefinitions/00000000-0000-0000-0000-000000000002'
    scope: '${cosmos.id}/dbs/enterprise_memory'
  }
  parent: cosmos
  name: guid(cosmos.id, my_project.id, '${cosmos.id}/sqlRoleDefinitions/00000000-0000-0000-0000-000000000002')
  dependsOn: [
    my_project_caphost
  ]
}

output id string = my_project.id

output name string = '${account_outputs_name}/my-project'

output endpoint string = my_project.properties.endpoints['AI Foundry API']

output endpointOrigin string = join(take(split(my_project.properties.endpoints['AI Foundry API'], '/'), 3), '/')

output principalId string = my_project.identity.principalId

output APPLICATION_INSIGHTS_CONNECTION_STRING string = my_project_ai.properties.ConnectionString