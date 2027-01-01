@description('The location for the resource(s) to be deployed.')
#disable-next-line no-unused-params
param location string = resourceGroup().location

param wpsName string

resource wps1 'Microsoft.SignalRService/webPubSub@2024-03-01' existing = {
  name: wpsName
}

resource abc 'Microsoft.SignalRService/webPubSub/hubs@2024-03-01' existing = {
  name: 'existinghub'
  parent: wps1
}