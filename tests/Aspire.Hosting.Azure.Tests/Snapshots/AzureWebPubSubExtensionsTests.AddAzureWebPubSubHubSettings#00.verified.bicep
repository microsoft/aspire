@description('The location for the resource(s) to be deployed.')
#disable-next-line no-unused-params
param location string = resourceGroup().location

param wps1_outputs_name string

resource wps1 'Microsoft.SignalRService/webPubSub@2024-03-01' existing = {
  name: wps1_outputs_name
}

resource hub1 'Microsoft.SignalRService/webPubSub/hubs@2024-03-01' = {
  name: 'hub1'
  properties: {
    eventHandlers: [
      {
        urlTemplate: 'http://fake2.com'
        userEventPattern: 'event1'
      }
      {
        urlTemplate: 'http://fake3.com'
        userEventPattern: '*'
        systemEvents: [
          'connect'
        ]
        auth: {
          type: 'ManagedIdentity'
          managedIdentity: {
            resource: 'abc'
          }
        }
      }
      {
        urlTemplate: 'http://fake1.com'
      }
    ]
    anonymousConnectPolicy: 'allow'
  }
  parent: wps1
}