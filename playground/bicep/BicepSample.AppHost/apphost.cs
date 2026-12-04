// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The playground build imports Aspire.AppHost.Sdk from source.
/*
#:sdk Aspire.AppHost.Sdk
*/
#:property IsAspireHost=true
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=BicepSample.AppHost
#:property RootNamespace=BicepSample.AppHost
#:property UserSecretsId=dafae173-3ac0-4100-8cab-602852cb28dd
#:property AspirePlaygroundReferences=Aspire.Hosting.Azure;Aspire.Hosting.Dotnet;Aspire.Hosting.Azure.KeyVault;Aspire.Hosting.Azure.Redis;Aspire.Hosting.Azure.CognitiveServices;Aspire.Hosting.Azure.PostgreSQL;Aspire.Hosting.Azure.CosmosDB;Aspire.Hosting.Azure.Storage;Aspire.Hosting.Azure.ServiceBus;Aspire.Hosting.Azure.SignalR;Aspire.Hosting.Azure.WebPubSub;Aspire.Hosting.Azure.AppConfiguration;Aspire.Hosting.Azure.ApplicationInsights;Aspire.Hosting.Azure.Sql

using Aspire.Hosting.Azure;
using Azure.Provisioning;
using Azure.Provisioning.Expressions;
using Azure.Provisioning.Sql;

var builder = DistributedApplication.CreateBuilder(args);

var parameter = builder.AddParameter("val");

AzureBicepResource? temp00 = null;

var bicep1 = builder.AddBicepTemplate("test", "test.bicep")
                   .WithParameter("test", parameter)
                   // This trick verifies the output reference is working regardless of declaration order
                   .WithParameter("p2", () => new BicepOutputReference("val0", temp00!))
                   .WithParameter("values", ["one", "two"]);

var bicep0 = builder.AddBicepTemplateString("test0",
            """
            param location string = ''
            output val0 string = location
            """
            );

temp00 = bicep0.Resource;

var kv = builder.AddAzureKeyVault("kv3");
var appConfig = builder.AddAzureAppConfiguration("appConfig").WithParameter("sku", "standard");
var storage = builder.AddAzureStorage("storage");
                    // .RunAsEmulator();

var blobs = storage.AddBlobs("blob");
var tables = storage.AddTables("table");
var queues = storage.AddQueues("queue");

var sql = builder.AddAzureSqlServer("sql");
if (string.Equals(builder.Configuration["Azure:Sql:ClearDefaultRoleAssignments"], bool.TrueString, StringComparison.OrdinalIgnoreCase))
{
    // Some policy-restricted subscriptions block Azure deployment scripts because
    // their backing storage account requires local authentication. Keep the normal
    // SQL role-assignment behavior by default, but allow this playground to use
    // the current deployment principal as SQL admin when that script is disabled.
    sql.ClearDefaultRoleAssignments();
    sql.ConfigureInfrastructure(infrastructure =>
    {
        var sqlAdministratorLogin = new ProvisioningParameter(AzureBicepResource.KnownParameters.PrincipalName, typeof(string));
        var sqlAdministratorObjectId = new ProvisioningParameter(AzureBicepResource.KnownParameters.PrincipalId, typeof(string));
        infrastructure.Add(sqlAdministratorLogin);
        infrastructure.Add(sqlAdministratorObjectId);

        var sqlServer = infrastructure.GetProvisionableResources().OfType<SqlServer>().Single();
        sqlServer.Administrators = new ServerExternalAdministrator
        {
            AdministratorType = SqlAdministratorType.ActiveDirectory,
            IsAzureADOnlyAuthenticationEnabled = true,
            Login = sqlAdministratorLogin,
            Sid = sqlAdministratorObjectId,
            TenantId = BicepFunction.GetSubscription().TenantId
        };
    });
}

var sqlServer = sql.AddDatabase("db");

var administratorLogin = builder.AddParameter("administratorLogin");
var administratorLoginPassword = builder.AddParameter("administratorLoginPassword", secret: true);
var pg = builder.AddAzurePostgresFlexibleServer("postgres2")
                .WithPasswordAuthentication(administratorLogin, administratorLoginPassword)
                .AddDatabase("db2");

var cosmosDb = builder.AddAzureCosmosDB("cosmos");
cosmosDb.AddCosmosDatabase("db3");

var logAnalytics = builder.AddAzureLogAnalyticsWorkspace("lawkspc");
var appInsights = builder.AddAzureApplicationInsights("ai", logAnalytics);

// To verify that AZD will populate the LAW parameter.
builder.AddAzureApplicationInsights("aiwithoutlaw");

var redis = builder.AddAzureManagedRedis("redis")
                   .WithAccessKeyAuthentication(kv);

var serviceBus = builder.AddAzureServiceBus("sb");

serviceBus.AddServiceBusQueue("queue1");

var topic1 = serviceBus.AddServiceBusTopic("topic1");
topic1.AddServiceBusSubscription("subscription1");
topic1.AddServiceBusSubscription("subscription2");
serviceBus.AddServiceBusTopic("topic2")
    .AddServiceBusSubscription("topic2sub", "subscription1");

var signalr = builder.AddAzureSignalR("signalr");
var webpubsub = builder.AddAzureWebPubSub("wps");
builder.AddDotnetProject("api", "../BicepSample.ApiService/Program.cs")
       .WithExternalHttpEndpoints()
       .WithReference(sqlServer)
       .WithReference(pg)
       .WithReference(cosmosDb)
       .WithReference(blobs)
       .WithReference(tables)
       .WithReference(queues)
       .WithReference(kv)
       .WithReference(appConfig)
       .WithReference(appInsights)
       .WithReference(redis)
       .WithReference(serviceBus)
       .WithReference(signalr)
       .WithReference(webpubsub)
       .WithEnvironment("bicepValue_test", bicep1.GetOutput("test"))
       .WithEnvironment("bicepValue0", bicep1.GetOutput("val0"))
       .WithEnvironment("bicepValue1", bicep1.GetOutput("val1"));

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
