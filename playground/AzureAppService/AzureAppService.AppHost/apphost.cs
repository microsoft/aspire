// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The playground build imports Aspire.AppHost.Sdk from source.
/*
#:sdk Aspire.AppHost.Sdk
*/
#:property IsAspireHost=true
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=AzureAppService.AppHost
#:property RootNamespace=AzureAppService.AppHost
#:property UserSecretsId=9dc69458-f2b4-4306-9dc5-f7b8e398a3a9
#:property AspirePlaygroundReferences=Aspire.Hosting.Azure.AppService;Aspire.Hosting.Azure.CosmosDB;Aspire.Hosting.Azure.Storage;Aspire.Hosting.AppHost;Aspire.Hosting.Dotnet

using Aspire.Hosting.Azure;
using Azure.Provisioning.Storage;

var builder = DistributedApplication.CreateBuilder(args);

builder.AddAzureAppServiceEnvironment("infra").WithDeploymentSlot("staging");

// Testing secret parameters
var param = builder.AddParameter("secretparam", "fakeSecret", secret: true);

// Testing kv secret refs
var cosmosDb = builder.AddAzureCosmosDB("account")
                      .RunAsEmulator(c => c.WithPersistentLifetime());

cosmosDb.AddCosmosDatabase("db");

// Testing managed identity
var storage = builder.AddAzureStorage("storage")
                     .ConfigureInfrastructure(infra =>
                     {
                         var storage = infra.GetProvisionableResources().OfType<StorageAccount>().Single();
                         storage.AllowBlobPublicAccess = false;
                     })
                     .RunAsEmulator(c => c.WithPersistentLifetime());
var blobs = storage.AddBlobs("blobs");

// Testing projects
builder.AddDotnetProject("api", "../AzureAppService.ApiService/Program.cs")
       .WithExternalHttpEndpoints()
       .WithReference(blobs)
       .WithRoleAssignments(storage, StorageBuiltInRole.StorageBlobDataContributor)
       .WithReference(cosmosDb)
       .WithEnvironment("VALUE", param)
       .WithEnvironment(context =>
       {
           if (context.Resource.TryGetLastAnnotation<AppIdentityAnnotation>(out var identity))
           {
               context.EnvironmentVariables["AZURE_PRINCIPAL_NAME"] = identity.IdentityResource.PrincipalName;
           }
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
