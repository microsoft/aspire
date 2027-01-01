@description('The location for the resource(s) to be deployed.')
#disable-next-line no-unused-params
param location string = resourceGroup().location

param existingResourceName string

resource eventHubs 'Microsoft.EventHub/namespaces@2024-01-01' existing = {
  name: existingResourceName
}

output eventHubsEndpoint string = eventHubs.properties.serviceBusEndpoint

output eventHubsHostName string = split(replace(eventHubs.properties.serviceBusEndpoint, 'https://', ''), ':')[0]

output name string = eventHubs.name

output id string = eventHubs.id