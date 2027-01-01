@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

#disable-next-line no-unused-params
param env_outputs_azure_container_apps_environment_default_domain string

param env_outputs_azure_container_apps_environment_id string

param customvalue string

resource api 'Microsoft.App/containerApps@2026-07-01' = {
  name: 'api'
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
          name: 'api'
          env: [
            {
              name: 'CUSTOM_VALUE'
              value: customvalue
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