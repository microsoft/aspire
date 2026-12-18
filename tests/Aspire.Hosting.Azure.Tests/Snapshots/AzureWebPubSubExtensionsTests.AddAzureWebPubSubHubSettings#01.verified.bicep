@description('The location for the resource(s) to be deployed.')
#disable-next-line no-unused-params
param location string = resourceGroup().location

param wps1_outputs_name string

param hub2_url_0 string

param hub2_url_1 string

param hub2_url_2 string

resource wps1 'Microsoft.SignalRService/webPubSub@2024-03-01' existing = {
  name: wps1_outputs_name
}

resource hub2 'Microsoft.SignalRService/webPubSub/hubs@2024-03-01' = {
  name: 'hub2'
  properties: {
    eventHandlers: [
      {
        urlTemplate: hub2_url_0
        userEventPattern: '*'
      }
      {
        urlTemplate: hub2_url_1
        userEventPattern: '*'
      }
      {
        urlTemplate: hub2_url_2
        userEventPattern: 'event1'
        systemEvents: [
          'connect'
          'connected'
        ]
      }
    ]
  }
  parent: wps1
}