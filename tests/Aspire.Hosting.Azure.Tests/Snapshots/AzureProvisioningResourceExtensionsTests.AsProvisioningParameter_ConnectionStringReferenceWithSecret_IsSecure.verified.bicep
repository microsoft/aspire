@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

@secure()
param db_connectionstring string