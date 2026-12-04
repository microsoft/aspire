// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The playground build imports Aspire.AppHost.Sdk from source.
/*
#:sdk Aspire.AppHost.Sdk
*/
#:property IsAspireHost=true
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=AzureContainerApps.AppHost
#:property RootNamespace=AzureContainerApps.AppHost
#:property UserSecretsId=9dc69458-f2b4-4306-9dc5-f7b8e398a3a9
#:property AspirePlaygroundReferences=Aspire.Hosting.Azure.AppContainers;Aspire.Hosting.Azure.CosmosDB;Aspire.Hosting.Azure.Storage;Aspire.Hosting.Azure.Redis;Aspire.Hosting.AppHost;Aspire.Hosting.Dotnet;Aspire.Hosting.Redis

using Aspire.Hosting.Azure;
using Azure.Provisioning.Storage;

var builder = DistributedApplication.CreateBuilder(args);

builder.AddAzureContainerAppEnvironment("infra");

var customDomain = builder.AddParameter("customDomain");
var certificateName = builder.AddParameter("certificateName");

// Testing secret parameters
var param = builder.AddParameter("secretparam", "fakeSecret", secret: true);

// Testing volumes
var redis = builder.AddRedis("cache")
    .WithPersistentLifetime()
    .WithDataVolume();

// Testing secret outputs
var cosmosDb = builder.AddAzureCosmosDB("account")
                      .WithAccessKeyAuthentication()
                      .RunAsEmulator(c => c.WithPersistentLifetime());

cosmosDb.AddCosmosDatabase("db");

// Testing a connection string
var storage = builder.AddAzureStorage("storage")
                     .RunAsEmulator(c => c.WithPersistentLifetime());
var blobs = storage.AddBlobs("blobs");

// Testing docker files

builder.AddDockerfile("pythonapp", "AppWithDocker");

// Testing projects
builder.AddDotnetProject("api", "../AzureContainerApps.ApiService/Program.cs")
       .WithExternalHttpEndpoints()
       .WithReference(blobs)
       .WithRoleAssignments(storage, StorageBuiltInRole.StorageBlobDataContributor)
       .WithReference(redis)
       .WithReference(cosmosDb)
       .WithEnvironment("VALUE", param)
       .WithEnvironment(context =>
       {
           if (context.Resource.TryGetLastAnnotation<AppIdentityAnnotation>(out var identity))
           {
               context.EnvironmentVariables["AZURE_PRINCIPAL_NAME"] = identity.IdentityResource.PrincipalName;
           }
       })
       .PublishAsAzureContainerApp((module, app) =>
       {
           app.ConfigureCustomDomain(customDomain, certificateName);

           // Scale to 0
           app.Template.Scale.MinReplicas = 0;
       });

#if !SKIP_DASHBOARD_REFERENCE
// This project is only added in playground projects to support development/debugging
// of the dashboard. It is not required in end developer code. Comment out this code
// or build with `/p:SkipDashboardReference=true`, to test end developer
// dashboard launch experience, Refer to Directory.Build.props for the path to
// the dashboard binary (defaults to the Aspire.Dashboard bin output in the
// artifacts dir).
builder.AddDotnetProject(KnownResourceNames.AspireDashboard, "../../../src/Aspire.Dashboard/Aspire.Dashboard.csproj");
#endif

builder.Build().Run();
