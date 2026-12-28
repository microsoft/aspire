@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

param env_outputs_azure_container_apps_environment_default_domain string

param env_outputs_azure_container_apps_environment_id string

resource web 'Microsoft.App/containerApps@2026-07-01' = {
  name: 'web'
  location: location
  properties: {
    environmentId: env_outputs_azure_container_apps_environment_id
    configuration: {
      activeRevisionsMode: 'Single'
    }
    template: {
      containers: [
        {
          image: 'myimage:latest'
          name: 'web'
          env: [
            {
              name: 'API_URL'
              value: 'https://api.${env_outputs_azure_container_apps_environment_default_domain}'
            }
            {
              name: 'API_HOST'
              value: 'api.${env_outputs_azure_container_apps_environment_default_domain}'
            }
            {
              name: 'API_TARGET_PORT'
              value: '8443'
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