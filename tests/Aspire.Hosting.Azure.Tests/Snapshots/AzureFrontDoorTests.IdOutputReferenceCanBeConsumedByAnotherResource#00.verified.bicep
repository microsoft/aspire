@description('The location for the resource(s) to be deployed.')
#disable-next-line no-unused-params
param location string = resourceGroup().location

param frontdoor_outputs_id string

output frontDoorId string = frontdoor_outputs_id