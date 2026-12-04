// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The playground build imports Aspire.AppHost.Sdk from source.
/*
#:sdk Aspire.AppHost.Sdk
*/
#:property IsAspireHost=true
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=AzureDataLakeEndToEnd.AppHost
#:property RootNamespace=AzureDataLakeEndToEnd.AppHost
#:property UserSecretsId=e38c5d9a-e8f9-4ed2-aa9e-d70a254edc92
#:property AspirePlaygroundReferences=Aspire.Hosting.AppHost;Aspire.Hosting.Dotnet;Aspire.Hosting.Azure.AppContainers;Aspire.Hosting.Azure.Storage

var builder = DistributedApplication.CreateBuilder(args);

var api = builder.AddDotnetProject("api", "../AzureDataLakeEndToEnd.WebApi/Program.cs");

builder.AddAzureContainerAppEnvironment("aca-env");

var storage = builder.AddAzureStorage("azure-storage");
var dataLake = storage.AddDataLake("data-lake");
var fileSystem = storage.AddDataLakeFileSystem("data-lake-file-system");

api.WithReference(dataLake).WaitFor(dataLake).WithReference(fileSystem).WaitFor(fileSystem);

builder.Build().Run();
