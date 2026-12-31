// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Extensions.Configuration;

namespace Aspire.Hosting.Utils;

// Publishing tests need web-project metadata, not a project on disk. Basic Helix
// work items do not have the checkout that generated project metadata points to.
public sealed class TestWebProjectMetadata : IProjectMetadata
{
    public string ProjectPath => Path.Combine(AppContext.BaseDirectory, "test-web-project.csproj");

    IConfiguration IProjectMetadata.Configuration { get; } = new ConfigurationManager();

    public LaunchSettings LaunchSettings { get; } = new()
    {
        Profiles = new()
        {
            // A profile URL enables the default HTTP and HTTPS publishing bindings.
            ["http"] = new() { CommandName = "Project", ApplicationUrl = "http://localhost:5000" }
        }
    };
}
