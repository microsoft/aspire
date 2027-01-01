@description('The location for the resource(s) to be deployed.')
#disable-next-line no-unused-params
param location string = resourceGroup().location

param existing_identity_name string

resource myidentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2024-11-30' existing = {
  name: existing_identity_name
}

resource federatedCredential0 'Microsoft.ManagedIdentity/userAssignedIdentities/federatedIdentityCredentials@2024-11-30' = {
  name: 'azure-devops'
  properties: {
    audiences: [
      (environment().name == 'AzureCloud') ? 'api://AzureADTokenExchange' : (environment().name == 'AzureUSGovernment') ? 'api://AzureADTokenExchangeUSGov' : (environment().name == 'AzureChinaCloud') ? 'api://AzureADTokenExchangeChina' : fail('Specify an audience for federated identity credentials when deploying to an unsupported Azure cloud.')
    ]
    issuer: 'https://login.microsoftonline.com/tenant/v2.0'
    subject: '/eid1/c/pub/t/org/sc/connection'
  }
  parent: myidentity
}

output id string = myidentity.id

output clientId string = myidentity.properties.clientId

output principalId string = myidentity.properties.principalId

output principalName string = myidentity.name

output name string = myidentity.name