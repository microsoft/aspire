extension 'br:registry.example/extensions/\${name}\'\\types:v1' as custom

@description('The location for the resource(s) to be deployed.')
#disable-next-line no-unused-params
param location string = resourceGroup().location