@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

param env_outputs_azure_container_apps_environment_default_domain string

param env_outputs_azure_container_apps_environment_id string

param api_identity_outputs_id string

param plain_value string

@secure()
param secret_value string

@secure()
param vault_secrets_password string

param api_identity_outputs_clientid string

resource api 'Microsoft.App/containerApps@2026-07-01' = {
  name: 'api'
  location: location
  properties: {
    environmentId: env_outputs_azure_container_apps_environment_id
    configuration: {
      secrets: [
        {
          name: 'secret'
          value: '${uriComponent(secret_value)}'
        }
        {
          name: 'vault-secret'
          value: '${uriComponent(vault_secrets_password)}'
        }
      ]
      activeRevisionsMode: 'Single'
      ingress: {
        external: true
        targetPort: 8080
        transport: 'http'
      }
    }
    template: {
      containers: [
        {
          image: 'image:latest'
          name: 'api'
          env: [
            {
              name: 'PLAIN'
              value: '${uriComponent(plain_value)}'
            }
            {
              name: 'SECRET'
              secretRef: 'secret'
            }
            {
              name: 'VAULT_SECRET'
              secretRef: 'vault-secret'
            }
            {
              name: 'AZURE_CLIENT_ID'
              value: api_identity_outputs_clientid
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
      '${api_identity_outputs_id}': { }
    }
  }
}