targetScope = 'subscription'

param resourceGroupName string

param location string

param principalId string

param search_rg string

param search_name string

resource rg 'Microsoft.Resources/resourceGroups@2023-07-01' = {
  name: resourceGroupName
  location: location
}

module cosmos 'cosmos/cosmos.bicep' = {
  name: 'cosmos'
  scope: resourceGroup('cosmos-rg')
  params: {
    location: location
  }
}

module storage 'storage/storage.bicep' = {
  name: 'storage'
  scope: rg
  params: {
    location: location
  }
}

module search 'search/search.bicep' = {
  name: 'search'
  scope: resourceGroup(search_rg)
  params: {
    location: location
    search_name: search_name
  }
}

module account 'account/account.bicep' = {
  name: 'account'
  scope: rg
  params: {
    location: location
  }
}

module my_project 'my-project/my-project.bicep' = {
  name: 'my-project'
  scope: rg
  params: {
    location: location
    account_outputs_name: account.outputs.name
    userPrincipalId: principalId
  }
}

module my_project_caphost_roles_cosmos 'my-project-caphost-roles-cosmos/my-project-caphost-roles-cosmos.bicep' = {
  name: 'my-project-caphost-roles-cosmos'
  scope: resourceGroup('cosmos-rg')
  params: {
    location: location
    my_project_outputs_id: my_project.outputs.id
    my_project_outputs_principalid: my_project.outputs.principalId
  }
}

module my_project_caphost_roles_search 'my-project-caphost-roles-search/my-project-caphost-roles-search.bicep' = {
  name: 'my-project-caphost-roles-search'
  scope: resourceGroup(search_rg)
  params: {
    location: location
    search_name: search_name
    my_project_outputs_id: my_project.outputs.id
    my_project_outputs_principalid: my_project.outputs.principalId
  }
}

module my_project_caphost 'my-project-caphost/my-project-caphost.bicep' = {
  name: 'my-project-caphost'
  scope: rg
  params: {
    location: location
    account_outputs_name: account.outputs.name
    storage_outputs_name: storage.outputs.name
    storage_outputs_blobendpoint: storage.outputs.blobEndpoint
    cosmos_outputs_connectionstring: cosmos.outputs.connectionString
    search_name: search_name
    search_rg: search_rg
  }
  dependsOn: [
    my_project_caphost_roles_cosmos
    my_project_caphost_roles_search
  ]
}

module my_project_caphost_data_cosmos 'my-project-caphost-data-cosmos/my-project-caphost-data-cosmos.bicep' = {
  name: 'my-project-caphost-data-cosmos'
  scope: resourceGroup('cosmos-rg')
  params: {
    location: location
    my_project_caphost_outputs_projectid: my_project_caphost.outputs.projectId
    my_project_outputs_principalid: my_project.outputs.principalId
  }
}