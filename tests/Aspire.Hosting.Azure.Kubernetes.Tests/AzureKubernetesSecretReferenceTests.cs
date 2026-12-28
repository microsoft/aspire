// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREAZURE003
#pragma warning disable ASPIREPIPELINES003

namespace Aspire.Hosting.Azure.Tests;

public class AzureKubernetesSecretReferenceTests(ITestOutputHelper outputHelper)
{
    // https://github.com/microsoft/aspire/issues/22544
    [Fact]
    public async Task DeferredConnectionValuesWithSecretsAreStoredInSecret()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = AzureKubernetesTestBuilder.Create(outputHelper, workspace);

        builder.AddAzureKubernetesEnvironment("aks");

        var db = builder.AddAzurePostgresFlexibleServer("pg")
            .WithPasswordAuthentication()
            .AddDatabase("appdb");

        builder.AddContainer("api", "nginx").WithReference(db);

        await using var app = builder.Build();
        await app.RunAsync();

        var templatesPath = Path.GetDirectoryName(Directory.EnumerateFiles(workspace.Path, "secrets.yaml", SearchOption.AllDirectories).Single())!;
        await Verify(await File.ReadAllTextAsync(Path.Combine(templatesPath, "config.yaml")), "yaml")
            .AppendContentAsFile(await File.ReadAllTextAsync(Path.Combine(templatesPath, "secrets.yaml")), "yaml");
    }
}
