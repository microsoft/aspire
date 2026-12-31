@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

param federatedCredential0 string

param subject string

param federatedCredential1 string

resource myidentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2024-11-30' = {
  name: take('myidentity-${uniqueString(resourceGroup().id)}', 128)
  location: location
}

resource federatedCredential0_2 'Microsoft.ManagedIdentity/userAssignedIdentities/federatedIdentityCredentials@2024-11-30' = {
  name: 'github'
  properties: {
    audiences: [
      (environment().name == 'AzureCloud') ? 'api://AzureADTokenExchange' : (environment().name == 'AzureUSGovernment') ? 'api://AzureADTokenExchangeUSGov' : (environment().name == 'AzureChinaCloud') ? 'api://AzureADTokenExchangeChina' : fail('Specify an audience for federated identity credentials when deploying to an unsupported Azure cloud.')
    ]
    issuer: federatedCredential0
    subject: subject
  }
  parent: myidentity
}

resource federatedCredential1_2 'Microsoft.ManagedIdentity/userAssignedIdentities/federatedIdentityCredentials@2024-11-30' = {
  name: 'azure-devops'
  properties: {
    audiences: [
      (environment().name == 'AzureCloud') ? 'api://AzureADTokenExchange' : (environment().name == 'AzureUSGovernment') ? 'api://AzureADTokenExchangeUSGov' : (environment().name == 'AzureChinaCloud') ? 'api://AzureADTokenExchangeChina' : fail('Specify an audience for federated identity credentials when deploying to an unsupported Azure cloud.')
    ]
    issuer: 'https://login.microsoftonline.com/tenant/v2.0'
    subject: '/eid1/c/pub/t/org/sc/connection'
  }
  parent: myidentity
  dependsOn: [
    federatedCredential0_2
  ]
}

output id string = myidentity.id

output clientId string = myidentity.properties.clientId

output principalId string = myidentity.properties.principalId

output principalName string = myidentity.name

output name string = myidentity.name