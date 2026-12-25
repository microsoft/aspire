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