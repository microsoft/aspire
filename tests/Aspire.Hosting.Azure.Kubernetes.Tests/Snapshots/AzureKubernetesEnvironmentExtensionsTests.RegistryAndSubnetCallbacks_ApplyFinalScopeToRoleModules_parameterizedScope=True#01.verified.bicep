@description('The location for the resource(s) to be deployed.')
#disable-next-line no-unused-params
param location string = resourceGroup().location

resource registry 'Microsoft.ContainerRegistry/registries@2025-04-01' existing = {
  name: 'existingacr'
}

output name string = registry.name

output loginServer string = registry.properties.loginServer

output id string = registry.id