@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

@secure()
param fromConnectionString string

resource mi 'Microsoft.ManagedIdentity/userAssignedIdentities@2024-11-30' = {
  name: take('mi-${uniqueString(resourceGroup().id)}', 128)
  location: location
}

output id string = mi.id

output clientId string = mi.properties.clientId

output principalId string = mi.properties.principalId

output principalName string = mi.name

output name string = mi.name