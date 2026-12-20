@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

param service_connection_issuer string

@secure()
param service_connection_subject string

resource myidentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2024-11-30' = {
  name: take('myidentity-${uniqueString(resourceGroup().id)}', 128)
  location: location
}

resource federatedCredential0 'Microsoft.ManagedIdentity/userAssignedIdentities/federatedIdentityCredentials@2024-11-30' = {
  name: 'azure-devops'
  properties: {
    audiences: [
      (environment().name == 'AzureCloud') ? 'api://AzureADTokenExchange' : (environment().name == 'AzureUSGovernment') ? 'api://AzureADTokenExchangeUSGov' : (environment().name == 'AzureChinaCloud') ? 'api://AzureADTokenExchangeChina' : fail('Specify an audience for federated identity credentials when deploying to an unsupported Azure cloud.')
    ]
    issuer: service_connection_issuer
    subject: service_connection_subject
  }
  parent: myidentity
}

output id string = myidentity.id

output clientId string = myidentity.properties.clientId

output principalId string = myidentity.properties.principalId

output principalName string = myidentity.name

output name string = myidentity.name