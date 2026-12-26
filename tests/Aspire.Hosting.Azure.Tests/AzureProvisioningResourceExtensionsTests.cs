// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Utils;
using Azure.Provisioning.AppContainers;

namespace Aspire.Hosting.Azure.Tests;

public class AzureProvisioningResourceExtensionsTests(ITestOutputHelper testOutputHelper)
{
    [Fact]
    public async Task AsProvisioningParameterTests()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

#pragma warning disable CS0618 // Retain legacy ProjectResource Azure publishing/provisioning contracts with synthetic metadata.
        var apiProject = builder.AddProject<Project>("api", launchProfileName: null)
#pragma warning restore CS0618
            .WithHttpsEndpoint();

        var endpointReference = apiProject.GetEndpoint("https");
        var referenceExpression = ReferenceExpression.Create($"prefix:{endpointReference.Property(EndpointProperty.HostAndPort)}");

        var resource1 = builder.AddAzureInfrastructure("resource1", infrastructure =>
        {
            var endpointAddressParam = endpointReference.AsProvisioningParameter(infrastructure, parameterName: "endpointAddressParam");
            var someExpressionParam = referenceExpression.AsProvisioningParameter(infrastructure, parameterName: "someExpressionParam");

            var app = new ContainerApp("app");
            app.Template.Scale.Rules =
            [
                new ContainerAppScaleRule()
                {
                    Name = "temp",
                    Custom = new ContainerAppCustomScaleRule()
                    {
                        CustomScaleRuleType= "external",
                        Metadata =
                        {
                            { "address", endpointAddressParam },
                            { "someExpression", someExpressionParam },
                        }
                    }
                }
            ];
            infrastructure.Add(app);
        });

        var manifest = await AzureManifestUtils.GetManifestWithBicep(resource1.Resource);

        var expectedManifest = """
            {
              "type": "azure.bicep.v0",
              "path": "resource1.module.bicep",
              "params": {
                "endpointAddressParam": "{api.bindings.https.url}",
                "someExpressionParam": "prefix:{api.bindings.https.host}:{api.bindings.https.port}"
              }
            }
            """;
        Assert.Equal(expectedManifest, manifest.ManifestNode.ToString());

        await Verify(manifest.BicepText, extension: "bicep");
            
    }

    [Fact]
    public async Task AsProvisioningParameter_ReferenceExpressionWithSecret_IsSecure()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var secret = builder.AddParameter("subject-secret", secret: true);

        var expression = ReferenceExpression.Create($"prefix-{secret}");

        var resource = builder.AddAzureInfrastructure("resource1", infrastructure =>
        {
            expression.AsProvisioningParameter(infrastructure, parameterName: "fromExpression");
        });

        var (_, bicep) = await AzureManifestUtils.GetManifestWithBicep(resource.Resource);

        await Verify(bicep, extension: "bicep");
    }

    [Fact]
    public async Task AsProvisioningParameter_UnnamedReferenceExpressionWithSecret_IsSecure()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var secret = builder.AddParameter("subject-secret", secret: true);

        var expression = ReferenceExpression.Create($"prefix-{secret}");

        var resource = builder.AddAzureInfrastructure("resource1", infrastructure =>
        {
            expression.AsProvisioningParameter(infrastructure);
        });

        var (_, bicep) = await AzureManifestUtils.GetManifestWithBicep(resource.Resource);

        await Verify(bicep, extension: "bicep");
    }

    [Fact]
    public async Task AsProvisioningParameter_SecretWithExplicitIsSecureFalse_IsNotSecure()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var secret = builder.AddParameter("subject-secret", secret: true);

        var expression = ReferenceExpression.Create($"prefix-{secret}");

        var resource = builder.AddAzureInfrastructure("resource1", infrastructure =>
        {
            expression.AsProvisioningParameter(infrastructure, isSecure: false);
        });

        var (_, bicep) = await AzureManifestUtils.GetManifestWithBicep(resource.Resource);

        await Verify(bicep, extension: "bicep");
    }

    [Fact]
    public async Task AsProvisioningParameter_ConnectionStringReferenceWithSecret_IsSecure()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var password = builder.AddParameter("password", secret: true);
        var db = builder.AddConnectionString("db", ReferenceExpression.Create($"Host=mydb;Password={password}"));
        var reference = new ConnectionStringReference(db.Resource, optional: false);

        var resource = builder.AddAzureInfrastructure("resource1", infrastructure =>
        {
            reference.AsProvisioningParameter(infrastructure);
        });

        var (_, bicep) = await AzureManifestUtils.GetManifestWithBicep(resource.Resource);

        await Verify(bicep, extension: "bicep");
    }

    private sealed class Project : IProjectMetadata
    {
        public string ProjectPath => "project";
    }
}
