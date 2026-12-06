@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

param foundry_outputs_name string

resource foundry 'Microsoft.CognitiveServices/accounts@2025-09-01' existing = {
  name: foundry_outputs_name
}

resource chat 'Microsoft.CognitiveServices/accounts/managedComputeDeployments@2026-11-01' existing = {
  name: 'existing-deployment'
  parent: foundry
}

output resourceId string = chat.id

output name string = 'existing-deployment'