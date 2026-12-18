@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

param foundry_outputs_name string

resource foundry 'Microsoft.CognitiveServices/accounts@2025-09-01' existing = {
  name: foundry_outputs_name
}

resource chat 'Microsoft.CognitiveServices/accounts/managedComputeDeployments@2026-11-01' = {
  name: 'chat'
  sku: {
    name: 'GlobalManagedCompute'
    capacity: 1
  }
  properties: {
    model: 'azureml://registries/azure-huggingface/models/google--gemma-4-26b-a4b-it/versions/7'
    deploymentTemplate: 'azureml://registries/azure-huggingface/deploymenttemplates/google--gemma-4-26b-a4b-it--256k-nvidia-a100/labels/latest'
    acceleratorType: 'A100_80GB'
    versionUpgradeOption: 'OnceNewDefaultVersionAvailable'
  }
  parent: foundry
}

output resourceId string = chat.id

output name string = 'chat'