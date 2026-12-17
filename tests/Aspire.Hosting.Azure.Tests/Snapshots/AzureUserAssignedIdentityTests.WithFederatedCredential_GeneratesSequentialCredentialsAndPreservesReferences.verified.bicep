@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

param issuer_value string

param repo_subject_value string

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
    issuer: 'https://login.microsoftonline.com/tenant/v2.0'
    subject: '/eid1/c/pub/t/org/sc/connection'
  }
  parent: myidentity
}

resource federatedCredential1 'Microsoft.ManagedIdentity/userAssignedIdentities/federatedIdentityCredentials@2024-11-30' = {
  name: 'github'
  properties: {
    audiences: [
      'custom-audience'
    ]
    issuer: issuer_value
    subject: repo_subject_value
  }
  parent: myidentity
  dependsOn: [
    federatedCredential0
  ]
}

output id string = myidentity.id

output clientId string = myidentity.properties.clientId

output principalId string = myidentity.properties.principalId

output principalName string = myidentity.name

output name string = myidentity.name