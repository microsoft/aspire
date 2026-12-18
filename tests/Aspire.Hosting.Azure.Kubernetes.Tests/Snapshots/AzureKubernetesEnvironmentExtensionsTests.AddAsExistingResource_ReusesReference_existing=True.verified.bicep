@description('The location for the resource(s) to be deployed.')
#disable-next-line no-unused-params
param location string = resourceGroup().location

resource aks 'Microsoft.ContainerService/managedClusters@2026-07-01' existing = {
  name: 'existing-cluster'
  scope: resourceGroup('existing-subscription', 'existing-rg')
}