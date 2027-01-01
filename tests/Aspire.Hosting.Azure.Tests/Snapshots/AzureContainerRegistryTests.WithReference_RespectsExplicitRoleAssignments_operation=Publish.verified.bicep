// Resource: consumer-identity
@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

resource consumer_identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2024-11-30' = {
  name: take('consumer_identity-${uniqueString(resourceGroup().id)}', 128)
  location: location
}

output id string = consumer_identity.id

output clientId string = consumer_identity.properties.clientId

output principalId string = consumer_identity.properties.principalId

output principalName string = consumer_identity.name

output name string = consumer_identity.name

// Resource: consumer-roles-registry
@description('The location for the resource(s) to be deployed.')
#disable-next-line no-unused-params
param location string = resourceGroup().location

param registry_outputs_name string

param principalId string

resource registry 'Microsoft.ContainerRegistry/registries@2025-04-01' existing = {
  name: registry_outputs_name
}

resource registry_AcrPush 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(registry.id, principalId, subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '8311e382-0749-4cb8-b61a-304f252e45ec'))
  properties: {
    principalId: principalId
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '8311e382-0749-4cb8-b61a-304f252e45ec')
    principalType: 'ServicePrincipal'
  }
  scope: registry
}

// Resource: registry
@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

resource registry 'Microsoft.ContainerRegistry/registries@2025-04-01' = {
  name: take('registry${uniqueString(resourceGroup().id)}', 50)
  location: location
  sku: {
    name: 'Basic'
  }
  tags: {
    'aspire-resource-name': 'registry'
  }
}

output name string = registry.name

output loginServer string = registry.properties.loginServer

output id string = registry.id

