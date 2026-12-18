@description('The location for the resource(s) to be deployed.')
#disable-next-line no-unused-params
param location string = resourceGroup().location

param wps1_outputs_name string

resource wps1 'Microsoft.SignalRService/webPubSub@2024-03-01' existing = {
  name: wps1_outputs_name
}

resource ABC 'Microsoft.SignalRService/webPubSub/hubs@2024-03-01' = {
  name: 'ABC'
  properties: {
    eventHandlers: [
      {
        urlTemplate: 'http://fake1.com'
        userEventPattern: '*'
      }
      {
        urlTemplate: 'http://fake.com'
      }
    ]
  }
  parent: wps1
}