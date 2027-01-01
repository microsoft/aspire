@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

#disable-next-line no-unused-params
param env_outputs_azure_container_apps_environment_default_domain string

param env_outputs_azure_container_apps_environment_id string

param env_outputs_azure_container_registry_endpoint string

param env_outputs_azure_container_registry_managed_identity_id string

param with_bind_mount_containerimage string

param env_outputs_bindmounts_with_bind_mount_0 string

resource with_bind_mount 'Microsoft.App/containerApps@2026-07-01' = {
  name: 'with-bind-mount'
  location: location
  properties: {
    environmentId: env_outputs_azure_container_apps_environment_id
    configuration: {
      activeRevisionsMode: 'Single'
      registries: [
        {
          server: env_outputs_azure_container_registry_endpoint
          identity: env_outputs_azure_container_registry_managed_identity_id
        }
      ]
    }
    template: {
      containers: [
        {
          image: with_bind_mount_containerimage
          name: 'with-bind-mount'
          volumeMounts: [
            {
              volumeName: 'bm0'
              mountPath: '/app/data'
            }
          ]
        }
      ]
      scale: {
        minReplicas: 1
      }
      volumes: [
        {
          name: 'bm0'
          storageType: 'AzureFile'
          storageName: env_outputs_bindmounts_with_bind_mount_0
        }
      ]
    }
  }
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${env_outputs_azure_container_registry_managed_identity_id}': { }
    }
  }
}