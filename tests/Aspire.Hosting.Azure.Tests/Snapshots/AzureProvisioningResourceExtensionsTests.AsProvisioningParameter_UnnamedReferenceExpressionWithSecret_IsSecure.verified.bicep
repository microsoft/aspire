@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

@secure()
param prefix_subject_secret_value string