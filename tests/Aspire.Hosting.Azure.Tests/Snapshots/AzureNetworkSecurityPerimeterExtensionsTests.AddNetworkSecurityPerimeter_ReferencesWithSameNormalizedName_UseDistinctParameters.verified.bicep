@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

param storage_region_value string

param storage_region_value_3 string

param storage_region_value_2 string

resource my_nsp 'Microsoft.Network/networkSecurityPerimeters@2025-05-01' = {
  name: take('mynsp${uniqueString(resourceGroup().id)}', 24)
  location: location
  tags: {
    'aspire-resource-name': 'my-nsp'
  }
}

resource my_nsp_profile 'Microsoft.Network/networkSecurityPerimeters/profiles@2025-05-01' = {
  name: 'defaultProfile'
  parent: my_nsp
}

resource my_nsp_profile_allow_storage_region 'Microsoft.Network/networkSecurityPerimeters/profiles/accessRules@2025-05-01' = {
  name: 'allow-storage-region'
  properties: {
    addressPrefixes: [
      storage_region_value
    ]
    direction: 'Inbound'
  }
  parent: my_nsp_profile
}

resource my_nsp_profile_allow_regional_storage_tag 'Microsoft.Network/networkSecurityPerimeters/profiles/accessRules@2025-05-01' = {
  name: 'allow-regional-storage-tag'
  properties: {
    direction: 'Inbound'
    serviceTags: [
      storage_region_value_3
      storage_region_value_3
    ]
  }
  parent: my_nsp_profile
}

output id string = my_nsp.id

output name string = my_nsp.name