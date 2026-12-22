@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

param env_outputs_azure_container_apps_environment_default_domain string

param env_outputs_azure_container_apps_environment_id string

param plain_value string

@secure()
param secret_value string

resource api 'Microsoft.App/containerApps@2026-07-01' = {
  name: 'api'
  location: location
  properties: {
    environmentId: env_outputs_azure_container_apps_environment_id
    configuration: {
      secrets: [
        {
          name: 'secret'
          value: uriComponent(secret_value)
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
              value: uriComponent(plain_value)
            }
            {
              name: 'SECRET'
              secretRef: 'secret'
            }
          ]
        }
      ]
      scale: {
        minReplicas: 1
      }
    }
  }
}