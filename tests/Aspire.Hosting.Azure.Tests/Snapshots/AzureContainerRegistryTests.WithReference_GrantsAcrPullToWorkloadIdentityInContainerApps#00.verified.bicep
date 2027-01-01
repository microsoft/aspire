@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

#disable-next-line no-unused-params
param env_outputs_azure_container_apps_environment_default_domain string

param env_outputs_azure_container_apps_environment_id string

param consumer_identity_outputs_id string

param registry_outputs_loginserver string

param consumer_identity_outputs_clientid string

resource consumer 'Microsoft.App/containerApps@2026-07-01' = {
  name: 'consumer'
  location: location
  properties: {
    environmentId: env_outputs_azure_container_apps_environment_id
    configuration: {
      activeRevisionsMode: 'Single'
    }
    template: {
      containers: [
        {
          image: 'unused:latest'
          name: 'consumer'
          env: [
            {
              name: 'ConnectionStrings__registry'
              value: registry_outputs_loginserver
            }
            {
              name: 'REGISTRY_HOST'
              value: registry_outputs_loginserver
            }
            {
              name: 'REGISTRY_URI'
              value: 'https://${registry_outputs_loginserver}'
            }
            {
              name: 'AZURE_CLIENT_ID'
              value: consumer_identity_outputs_clientid
            }
            {
              name: 'AZURE_TOKEN_CREDENTIALS'
              value: 'ManagedIdentityCredential'
            }
          ]
        }
      ]
      scale: {
        minReplicas: 1
      }
    }
  }
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${consumer_identity_outputs_id}': { }
    }
  }
}