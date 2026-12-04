// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=AzureAppConfiguration.Web
#:property RootNamespace=AzureAppConfiguration.Web
#:property AspirePlaygroundReferences=Aspire.Microsoft.Extensions.Configuration.AzureAppConfiguration
#:package Microsoft.Azure.AppConfiguration.AspNetCore

var builder = WebApplication.CreateBuilder(args);

builder.AddAzureAppConfiguration("appconfig", configureOptions: options =>
{
    options.ConfigureRefresh(refresh =>
    {
        refresh.RegisterAll();
        refresh.SetRefreshInterval(TimeSpan.FromSeconds(10));
    });
});

var app = builder.Build();

app.MapGet("/message", (IConfiguration config) =>
{
    var message = config["Message"];
    return new { Message = message };
});

// Use Azure App Configuration middleware for dynamic configuration refresh.
app.UseAzureAppConfiguration();

app.Run();
