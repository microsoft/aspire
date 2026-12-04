// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=Stress.Empty
#:property RootNamespace=Stress.Empty
#:project ../../Playground.ServiceDefaults/Playground.ServiceDefaults.csproj

using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);

builder.AddServiceDefaults();

var app = builder.Build();

app.Run();
