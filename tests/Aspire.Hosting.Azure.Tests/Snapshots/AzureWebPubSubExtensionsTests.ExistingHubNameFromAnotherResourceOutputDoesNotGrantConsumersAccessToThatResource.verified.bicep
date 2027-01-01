@description('The location for the resource(s) to be deployed.')
#disable-next-line no-unused-params
param location string = resourceGroup().location

param wps1_outputs_name string

param kv_outputs_hubname string

resource wps1 'Microsoft.SignalRService/webPubSub@2024-03-01' existing = {
  name: wps1_outputs_name
}

resource chat 'Microsoft.SignalRService/webPubSub/hubs@2024-03-01' existing = {
  name: kv_outputs_hubname
  parent: wps1
}

output name string = chat.name