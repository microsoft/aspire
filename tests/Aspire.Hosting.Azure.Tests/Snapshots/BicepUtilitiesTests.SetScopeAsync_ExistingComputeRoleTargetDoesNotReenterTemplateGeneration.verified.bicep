@description('The location for the resource(s) to be deployed.')
#disable-next-line no-unused-params
param location string = resourceGroup().location

resource env 'Microsoft.App/managedEnvironments@2026-07-01' existing = {
  name: 'existing-env'
}