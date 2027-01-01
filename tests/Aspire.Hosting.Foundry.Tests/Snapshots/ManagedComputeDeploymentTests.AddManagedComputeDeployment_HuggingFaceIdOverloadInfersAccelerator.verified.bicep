@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

param foundry_outputs_name string

resource foundry 'Microsoft.CognitiveServices/accounts@2025-09-01' existing = {
  name: foundry_outputs_name
}

resource granite 'Microsoft.CognitiveServices/accounts/managedComputeDeployments@2026-11-01' = {
  name: 'granite'
  sku: {
    name: 'GlobalManagedCompute'
    capacity: 1
  }
  properties: {
    model: 'azureml://registries/azure-huggingface/models/ibm-granite--granite-4.2-30b/versions/3'
    deploymentTemplate: 'azureml://registries/azure-huggingface/deploymenttemplates/ibm-granite--granite-4-2-30b--128k-nvidia-2xa100/labels/latest'
    acceleratorType: 'A100_80GB'
    versionUpgradeOption: 'OnceNewDefaultVersionAvailable'
  }
  parent: foundry
}

output resourceId string = granite.id

output name string = 'granite'