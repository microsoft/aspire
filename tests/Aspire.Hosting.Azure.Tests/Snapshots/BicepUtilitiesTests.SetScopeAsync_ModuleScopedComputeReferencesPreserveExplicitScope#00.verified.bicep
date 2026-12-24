@description('The location for the resource(s) to be deployed.')
#disable-next-line no-unused-params
param location string = resourceGroup().location

param identity_outputs_id string

param identity_outputs_clientid string

resource sandbox 'Microsoft.App/sandboxGroups@2026-02-01-preview' existing = {
  name: 'existing-sandbox'
}

output id string = sandbox.id

output name string = sandbox.name

output location string = sandbox.location

output imagePullIdentityClientId string = identity_outputs_clientid