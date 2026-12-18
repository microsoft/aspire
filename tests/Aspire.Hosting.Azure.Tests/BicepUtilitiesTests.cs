// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure.Provisioning;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Azure.Tests;

public class BicepUtilitiesTests(ITestOutputHelper testOutputHelper)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetScopeAsync_ExistingComputeEnvironmentDoesNotChangeModuleScope(bool appService)
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        AzureBicepResource resource = appService
            ? builder.AddAzureAppServiceEnvironment("env")
                .AsExistingInResourceGroup("existing-env", "existing-rg", "existing-subscription").Resource
            : builder.AddAzureContainerAppEnvironment("env")
                .AsExistingInResourceGroup("existing-env", "existing-rg", "existing-subscription").Resource;

        var scope = new JsonObject();
        await BicepUtilities.SetScopeAsync(scope, resource, builder.ExecutionContext);

        Assert.Single(scope);
        Assert.Null(scope["resourceGroup"]);

        resource.Scope = new AzureBicepResourceScope("module-rg", "module-subscription");
        await BicepUtilities.SetScopeAsync(scope, resource, builder.ExecutionContext);

        Assert.Equal("module-rg", scope["resourceGroup"]?.GetValue<string>());
        Assert.Equal("module-subscription", scope["subscription"]?.GetValue<string>());

        using var template = resource.GetBicepTemplateFile();
        await Verify(await File.ReadAllTextAsync(template.Path), "bicep").UseParameters(appService);
    }

    [Fact]
    public async Task SetScopeAsync_ExistingComputeRoleTargetDoesNotReenterTemplateGeneration()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var environment = builder.AddAzureContainerAppEnvironment("env")
            .AsExistingInResourceGroup("existing-env", "existing-rg", "existing-subscription");
        var configurationCount = 0;
        environment.ConfigureInfrastructure(_ => configurationCount++);
        var roles = new AzureRoleAssignmentResource("roles", environment.Resource, null, null, infrastructure =>
            environment.Resource.AddAsExistingResource(infrastructure));
        environment.Resource.RegisterRoleAssignmentScope(roles);

        var moduleScope = new JsonObject();
        await BicepUtilities.SetScopeAsync(moduleScope, environment.Resource, builder.ExecutionContext);
        await BicepUtilities.SetScopeAsync(moduleScope, environment.Resource, builder.ExecutionContext);

        Assert.Equal(1, configurationCount);
        Assert.Single(moduleScope);
        Assert.Null(moduleScope["resourceGroup"]);
        Assert.Equal("existing-rg", roles.Scope!.ResourceGroup);
        Assert.Equal("existing-subscription", roles.Scope.Subscription);
        Assert.Contains(environment.Resource, roles.References);
        using var template = roles.GetBicepTemplateFile();
        await Verify(await File.ReadAllTextAsync(template.Path), "bicep");
    }

    [Fact]
    public async Task SetScopeAsync_ExistingResourceStillUsesAnnotationScope()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var resource = builder.AddAzureStorage("storage")
            .AsExistingInResourceGroup("existing-storage", "existing-rg", "existing-subscription").Resource;

        var scope = new JsonObject();
        await BicepUtilities.SetScopeAsync(scope, resource, builder.ExecutionContext);

        Assert.Equal("existing-rg", scope["resourceGroup"]?.GetValue<string>());
        Assert.Equal("existing-subscription", scope["subscription"]?.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetScopeAsync_ExistingComputeEnvironmentWithModuleScopedReferenceUsesAnnotationScope(bool foundryProject)
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        AzureBicepResource resource;
        if (foundryProject)
        {
            resource = builder.AddFoundry("foundry")
                .AsExistingInResourceGroup("existing-account", "existing-rg", "existing-subscription")
                .AddProject("project")
                .AsExistingInResourceGroup("existing-project", "existing-rg", "existing-subscription").Resource;
        }
        else
        {
            var identity = builder.AddAzureUserAssignedIdentity("identity")
                .AsExistingInResourceGroup("existing-identity", "existing-rg", "existing-subscription");
            resource = builder.AddAzureSandboxGroup("sandbox")
                .WithAcrPullIdentity(identity)
                .AsExistingInResourceGroup("existing-sandbox", "existing-rg", "existing-subscription").Resource;
        }

        var scope = new JsonObject();
        await BicepUtilities.SetScopeAsync(scope, resource, builder.ExecutionContext);

        Assert.Equal("existing-rg", scope["resourceGroup"]?.GetValue<string>());
        Assert.Equal("existing-subscription", scope["subscription"]?.GetValue<string>());
    }

    [Fact]
    public async Task SetScopeAsync_ModuleScopedComputeReferencesPreserveExplicitScope()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var identity = builder.AddAzureUserAssignedIdentity("identity")
            .AsExistingInResourceGroup("existing-identity", "existing-rg", "existing-subscription");
        var resource = builder.AddAzureSandboxGroup("sandbox")
            .WithAcrPullIdentity(identity)
            .AsExistingInResourceGroup("existing-sandbox", "existing-rg", "existing-subscription").Resource;
        var explicitScope = new AzureBicepResourceScope("module-rg", "module-subscription");
        resource.Scope = explicitScope;
        var roles = new AzureRoleAssignmentResource("roles", resource, null, null, infrastructure =>
            resource.AddAsExistingResource(infrastructure));
        resource.RegisterRoleAssignmentScope(roles);
        var consumer = new AzureProvisioningResource("consumer", infrastructure =>
            resource.AddAsExistingResource(infrastructure))
        {
            Scope = new AzureBicepResourceScope("consumer-rg", "consumer-subscription")
        };

        // Generate the consumer first so the reference cannot depend on prior source materialization.
        var consumerBicep = consumer.GetBicepTemplateString();
        var scope = new JsonObject();
        await BicepUtilities.SetScopeAsync(scope, resource, builder.ExecutionContext);

        Assert.Equal("module-rg", scope["resourceGroup"]?.GetValue<string>());
        Assert.Equal("module-subscription", scope["subscription"]?.GetValue<string>());
        Assert.Same(explicitScope, resource.Scope);
        Assert.Same(explicitScope, roles.Scope);
        await Verify(resource.GetBicepTemplateString(), "bicep")
            .AppendContentAsFile(roles.GetBicepTemplateString(), "bicep")
            .AppendContentAsFile(consumerBicep, "bicep");
    }

    [Theory]
    [InlineData(DistributedApplicationOperation.Run, null, "", null)]
    [InlineData(DistributedApplicationOperation.Run, "dev-a", "dev-a", null)]
    [InlineData(DistributedApplicationOperation.Publish, "production", "production", null)]
    [InlineData(DistributedApplicationOperation.Run, "dev-a", "explicit", "explicit")]
    [InlineData(DistributedApplicationOperation.Publish, "production", "explicit", "explicit")]
    public async Task TenantResourceSuffix_ResolvesConfigurationAndExplicitOverrides(
        DistributedApplicationOperation operation, string? configuredSuffix, string expectedSuffix, string? parameterOverride)
    {
        using var builder = TestDistributedApplicationBuilder.Create(operation, testOutputHelper);
        builder.Configuration["Azure:TenantResourceSuffix"] = configuredSuffix;
        var resource = builder.AddBicepTemplateString("registration", "param tenantResourceSuffix string = ''");
        if (parameterOverride is null)
        {
            resource.WithParameter(AzureBicepResource.KnownParameters.TenantResourceSuffix);
        }
        else
        {
            resource.WithParameter(AzureBicepResource.KnownParameters.TenantResourceSuffix, parameterOverride);
        }
        using var app = builder.Build();
        var parameters = new JsonObject();

        await BicepUtilities.SetParametersAsync(parameters, resource.Resource, builder.ExecutionContext, skipKnownValues: true);

        Assert.Equal(expectedSuffix, parameters["tenantResourceSuffix"]!["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task TenantResourceSuffix_ChangesInvalidateDeploymentChecksum()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        builder.Configuration["Azure:TenantResourceSuffix"] = "dev-a";
        var deploymentState = ProvisioningTestHelpers.CreateUserSecretsManager();
        builder.Services.AddSingleton<IDeploymentStateManager>(deploymentState);
        var resource = builder.AddBicepTemplateString("registration", "param tenantResourceSuffix string = ''")
            .WithParameter(AzureBicepResource.KnownParameters.TenantResourceSuffix);
        using var app = builder.Build();
        var parameters = new JsonObject();
        await BicepUtilities.SetParametersAsync(parameters, resource.Resource, builder.ExecutionContext);
        var originalChecksum = BicepUtilities.GetChecksum(resource.Resource, parameters, null);
        var cached = await deploymentState.AcquireSectionAsync("Azure:Deployments:registration");
        cached.Data[BicepUtilities.DeploymentStateParametersKey] = parameters.ToJsonString();

        Assert.Equal(originalChecksum, await BicepUtilities.GetCurrentChecksumAsync(
            resource.Resource, cached, builder.ExecutionContext, NullLogger.Instance));

        var azureState = await deploymentState.AcquireSectionAsync("Azure");
        azureState.Data["TenantResourceSuffix"] = "dev-b";
        await deploymentState.SaveSectionAsync(azureState);

        var changedChecksum = await BicepUtilities.GetCurrentChecksumAsync(
            resource.Resource, cached, builder.ExecutionContext, NullLogger.Instance);
        Assert.NotNull(changedChecksum);
        Assert.NotEqual(originalChecksum, changedChecksum);

        azureState.Data["TenantResourceSuffix"] = string.Empty;
        await deploymentState.SaveSectionAsync(azureState);
        parameters.Clear();
        await BicepUtilities.SetParametersAsync(parameters, resource.Resource, builder.ExecutionContext);
        Assert.Equal(string.Empty, parameters["tenantResourceSuffix"]!["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task SetParametersTranslatesParametersToARMCompatibleJsonParameters()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var bicep0 = builder.AddBicepTemplateString("bicep0", "param name string")
               .WithParameter("name", "david");

        var parameters = new JsonObject();
        await BicepUtilities.SetParametersAsync(parameters, bicep0.Resource, builder.ExecutionContext);

        Assert.Single(parameters);
        Assert.Equal("david", parameters["name"]?["value"]?.ToString());
    }

    [Fact]
    public async Task SetParametersTranslatesCompatibleParameterTypes()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var container = builder.AddContainer("foo", "image")
            .WithHttpEndpoint()
            .WithEndpoint("http", e =>
            {
                e.AllocatedEndpoint = new(e, "localhost", 1023);
            });

        builder.Configuration["Parameters:param"] = "paramValue";

        var connectionStringResource = builder.CreateResourceBuilder(
            new ResourceWithConnectionString("A", "connection string"));

        var param = builder.AddParameter("param");

        var bicep0 = builder.AddBicepTemplateString("bicep0", "param name string")
               .WithParameter("name", "john")
               .WithParameter("age", () => 20)
               .WithParameter("values", ["a", "b", "c"])
               .WithParameter("conn", connectionStringResource)
               .WithParameter("jsonObj", new JsonObject { ["key"] = "value" })
               .WithParameter("param", param)
               .WithParameter("expr", ReferenceExpression.Create($"{param.Resource}/1"))
               .WithParameter("endpoint", container.GetEndpoint("http"));

        var parameters = new JsonObject();
        await BicepUtilities.SetParametersAsync(parameters, bicep0.Resource, builder.ExecutionContext);

        Assert.Equal(8, parameters.Count);
        Assert.Equal("john", parameters["name"]?["value"]?.ToString());
        Assert.Equal(20, parameters["age"]?["value"]?.GetValue<int>());
        Assert.Equal(["a", "b", "c"], parameters["values"]?["value"]?.AsArray()?.Select(v => v?.ToString()) ?? []);
        Assert.Equal("connection string", parameters["conn"]?["value"]?.ToString());
        Assert.Equal("value", parameters["jsonObj"]?["value"]?["key"]?.ToString());
        Assert.Equal("paramValue", parameters["param"]?["value"]?.ToString());
        Assert.Equal("paramValue/1", parameters["expr"]?["value"]?.ToString());
        Assert.Equal("http://localhost:1023", parameters["endpoint"]?["value"]?.ToString());

        // We don't yet process relationships set via the callbacks
        // so we don't see the testResource2 nor exe1
        Assert.True(bicep0.Resource.TryGetAnnotationsOfType<ResourceRelationshipAnnotation>(out var relationships));
        Assert.Collection(relationships.DistinctBy(r => (r.Resource, r.Type)),
            r =>
            {
                Assert.Equal("Reference", r.Type);
                Assert.Equal(connectionStringResource.Resource, r.Resource);
            },
            r =>
            {
                Assert.Equal("Reference", r.Type);
                Assert.Equal(param.Resource, r.Resource);
            },
            r =>
            {
                Assert.Equal("Reference", r.Type);
                Assert.Equal(container.Resource, r.Resource);
            });
    }

    [Theory]
    [InlineData(DistributedApplicationOperation.Run)]
    [InlineData(DistributedApplicationOperation.Publish)]
    public async Task SetParametersAsync_PassesExecutionContextToValueProviders(DistributedApplicationOperation operation)
    {
        using var builder = TestDistributedApplicationBuilder.Create(operation, testOutputHelper);
        var bicep = builder.AddBicepTemplateString("test", "param value string").Resource;
        using var cts = new CancellationTokenSource();
        var callCount = 0;
        var valueProvider = new TestContextValueProvider((context, cancellationToken) =>
        {
            Assert.Same(builder.ExecutionContext, context.ExecutionContext);
            Assert.Same(bicep, context.Caller);
            Assert.Equal(cts.Token, cancellationToken);
            callCount++;
            return new("context-value");
        });

        bicep.Parameters["value"] = valueProvider;
        bicep.Parameters["deferred"] = () => valueProvider;
        bicep.Parameters["expression"] = ReferenceExpression.Create($"{valueProvider}/suffix");

        var parameters = new JsonObject();
        await BicepUtilities.SetParametersAsync(parameters, bicep, builder.ExecutionContext, cancellationToken: cts.Token);

        Assert.Equal(3, callCount);
        Assert.Equal(3, parameters.Count);
        Assert.Equal("context-value", parameters["value"]?["value"]?.GetValue<string>());
        Assert.Equal("context-value", parameters["deferred"]?["value"]?.GetValue<string>());
        Assert.Equal("context-value/suffix", parameters["expression"]?["value"]?.GetValue<string>());
    }

    [Fact]
    public async Task ResourceWithTheSameBicepTemplateAndParametersHaveTheSameCheckSum()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var bicep0 = builder.AddBicepTemplateString("bicep0", "param name string")
                       .WithParameter("name", "david")
                       .WithParameter("age", () => 20)
                       .WithParameter("values", ["a", "b", "c"])
                       .WithParameter("jsonObj", new JsonObject { ["key"] = "value" });

        var bicep1 = builder.AddBicepTemplateString("bicep1", "param name string")
                       .WithParameter("name", "david")
                       .WithParameter("age", () => 20)
                       .WithParameter("values", ["a", "b", "c"])
                       .WithParameter("jsonObj", new JsonObject { ["key"] = "value" });

        var parameters0 = new JsonObject();
        await BicepUtilities.SetParametersAsync(parameters0, bicep0.Resource, builder.ExecutionContext);
        var checkSum0 = BicepUtilities.GetChecksum(bicep0.Resource, parameters0, null);

        var parameters1 = new JsonObject();
        await BicepUtilities.SetParametersAsync(parameters1, bicep1.Resource, builder.ExecutionContext);
        var checkSum1 = BicepUtilities.GetChecksum(bicep1.Resource, parameters1, null);

        Assert.Equal(checkSum0, checkSum1);
    }

    [Fact]
    public async Task ResourceWithSameTemplateButDifferentParametersHaveDifferentChecksums()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var bicep0 = builder.AddBicepTemplateString("bicep0", "param name string")
                       .WithParameter("name", "david")
                       .WithParameter("age", () => 20)
                       .WithParameter("values", ["a", "b", "c"]);

        var bicep1 = builder.AddBicepTemplateString("bicep1", "param name string")
                       .WithParameter("name", "david")
                       .WithParameter("age", () => 20)
                       .WithParameter("values", ["a", "b", "c"])
                       .WithParameter("jsonObj", new JsonObject { ["key"] = "value" });

        var parameters0 = new JsonObject();
        await BicepUtilities.SetParametersAsync(parameters0, bicep0.Resource, builder.ExecutionContext);
        var checkSum0 = BicepUtilities.GetChecksum(bicep0.Resource, parameters0, null);

        var parameters1 = new JsonObject();
        await BicepUtilities.SetParametersAsync(parameters1, bicep1.Resource, builder.ExecutionContext);
        var checkSum1 = BicepUtilities.GetChecksum(bicep1.Resource, parameters1, null);

        Assert.NotEqual(checkSum0, checkSum1);
    }

    [Fact]
    public async Task ResourceWithDifferentScopeHaveDifferentChecksums()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var bicep0 = builder.AddBicepTemplateString("bicep0", "param name string")
                       .WithParameter("key", "value");
        bicep0.Resource.Scope = new("rg0");

        var bicep1 = builder.AddBicepTemplateString("bicep1", "param name string")
                       .WithParameter("key", "value");
        bicep1.Resource.Scope = new("rg1");

        var parameters0 = new JsonObject();
        var scope0 = new JsonObject();
        await BicepUtilities.SetParametersAsync(parameters0, bicep0.Resource, builder.ExecutionContext);
        await BicepUtilities.SetScopeAsync(scope0, bicep0.Resource, builder.ExecutionContext);
        var checkSum0 = BicepUtilities.GetChecksum(bicep0.Resource, parameters0, scope0);

        var parameters1 = new JsonObject();
        var scope1 = new JsonObject();
        await BicepUtilities.SetParametersAsync(parameters1, bicep1.Resource, builder.ExecutionContext);
        await BicepUtilities.SetScopeAsync(scope1, bicep1.Resource, builder.ExecutionContext);
        var checkSum1 = BicepUtilities.GetChecksum(bicep1.Resource, parameters1, scope1);

        Assert.NotEqual(checkSum0, checkSum1);
    }

    [Fact]
    public async Task ResourceWithSameScopeHaveSameChecksums()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var bicep0 = builder.AddBicepTemplateString("bicep0", "param name string")
                       .WithParameter("key", "value");
        bicep0.Resource.Scope = new("rg0");

        var bicep1 = builder.AddBicepTemplateString("bicep1", "param name string")
                       .WithParameter("key", "value");
        bicep1.Resource.Scope = new("rg0");

        var parameters0 = new JsonObject();
        var scope0 = new JsonObject();
        await BicepUtilities.SetParametersAsync(parameters0, bicep0.Resource, builder.ExecutionContext);
        await BicepUtilities.SetScopeAsync(scope0, bicep0.Resource, builder.ExecutionContext);
        var checkSum0 = BicepUtilities.GetChecksum(bicep0.Resource, parameters0, scope0);

        var parameters1 = new JsonObject();
        var scope1 = new JsonObject();
        await BicepUtilities.SetParametersAsync(parameters1, bicep1.Resource, builder.ExecutionContext);
        await BicepUtilities.SetScopeAsync(scope1, bicep1.Resource, builder.ExecutionContext);
        var checkSum1 = BicepUtilities.GetChecksum(bicep1.Resource, parameters1, scope1);

        Assert.Equal(checkSum0, checkSum1);
    }

    [Fact]
    public void GetChecksum_ReturnsSameChecksum_ForSameInputs()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var bicep1 = builder.AddBicepTemplateString("test1", "param name string").Resource;
        var bicep2 = builder.AddBicepTemplateString("test2", "param name string").Resource;
        
        var parameters = new JsonObject
        {
            ["param1"] = new JsonObject { ["value"] = "value1" }
        };

        // Act
        var checksum1 = BicepUtilities.GetChecksum(bicep1, parameters, null);
        var checksum2 = BicepUtilities.GetChecksum(bicep2, parameters, null);

        // Assert
        Assert.Equal(checksum1, checksum2);
    }

    [Fact]
    public void GetChecksum_ReturnsDifferentChecksum_ForDifferentParameters()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var bicep = builder.AddBicepTemplateString("test", "param name string").Resource;
        
        var parameters1 = new JsonObject
        {
            ["param1"] = new JsonObject { ["value"] = "value1" }
        };
        
        var parameters2 = new JsonObject
        {
            ["param1"] = new JsonObject { ["value"] = "value2" }
        };

        // Act
        var checksum1 = BicepUtilities.GetChecksum(bicep, parameters1, null);
        var checksum2 = BicepUtilities.GetChecksum(bicep, parameters2, null);

        // Assert
        Assert.NotEqual(checksum1, checksum2);
    }

    [Fact]
    public void GetChecksum_ReturnsDifferentChecksum_ForDifferentScope()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var bicep = builder.AddBicepTemplateString("test", "param name string").Resource;
        
        var parameters = new JsonObject
        {
            ["param1"] = new JsonObject { ["value"] = "value1" }
        };
        
        var scope1 = new JsonObject { ["resourceGroup"] = "rg1" };
        var scope2 = new JsonObject { ["resourceGroup"] = "rg2" };

        // Act
        var checksum1 = BicepUtilities.GetChecksum(bicep, parameters, scope1);
        var checksum2 = BicepUtilities.GetChecksum(bicep, parameters, scope2);

        // Assert
        Assert.NotEqual(checksum1, checksum2);
    }

    [Theory]
    [InlineData("value1", "value1", true)]
    [InlineData("value1", "value2", false)]
    [InlineData(null, null, true)]
    [InlineData("value1", null, false)]
    [InlineData(null, "value1", false)]
    public void GetChecksum_ConsistentBehavior_ForParameterComparisons(string? value1, string? value2, bool shouldEqual)
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var bicep = builder.AddBicepTemplateString("test", "param name string").Resource;
        
        var parameters1 = new JsonObject
        {
            ["param1"] = new JsonObject { ["value"] = value1 }
        };
        
        var parameters2 = new JsonObject
        {
            ["param1"] = new JsonObject { ["value"] = value2 }
        };

        // Act
        var checksum1 = BicepUtilities.GetChecksum(bicep, parameters1, null);
        var checksum2 = BicepUtilities.GetChecksum(bicep, parameters2, null);

        // Assert
        if (shouldEqual)
        {
            Assert.Equal(checksum1, checksum2);
        }
        else
        {
            Assert.NotEqual(checksum1, checksum2);
        }
    }

    [Fact]
    public async Task SetParametersAsync_IncludesAllParametersWhenSkipDynamicValuesIsFalse()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var bicep = builder.AddBicepTemplateString("test", "param name string").Resource;
        bicep.Parameters["normalParam"] = "normalValue";
        bicep.Parameters[AzureBicepResource.KnownParameters.PrincipalId] = "someId";
        bicep.Parameters[AzureBicepResource.KnownParameters.Location] = "someLocation";
        
        var parameters = new JsonObject();

        // Act
        await BicepUtilities.SetParametersAsync(parameters, bicep, builder.ExecutionContext);

        // Assert
        Assert.Equal(3, parameters.Count);
        Assert.True(parameters.ContainsKey("normalParam"));
        Assert.True(parameters.ContainsKey(AzureBicepResource.KnownParameters.PrincipalId));
        Assert.True(parameters.ContainsKey(AzureBicepResource.KnownParameters.Location));
    }

    [Fact]
    public async Task SetScopeAsync_SetsResourceGroupFromScope()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var bicep = builder.AddBicepTemplateString("test", "param name string").Resource;
        bicep.Scope = new("test-rg");

        var scope = new JsonObject();

        await BicepUtilities.SetScopeAsync(scope, bicep, builder.ExecutionContext);

        Assert.Single(scope);
        Assert.Equal("test-rg", scope["resourceGroup"]?.ToString());
    }

    [Fact]
    public async Task SetScopeAsync_SetsResourceGroupAndSubscriptionFromScope()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var bicep = builder.AddBicepTemplateString("test", "param name string").Resource;
        bicep.Scope = new("test-rg", "12345678-1234-1234-1234-123456789012");

        var scope = new JsonObject();

        await BicepUtilities.SetScopeAsync(scope, bicep, builder.ExecutionContext);

        Assert.Equal(2, scope.Count);
        Assert.Equal("test-rg", scope["resourceGroup"]?.ToString());
        Assert.Equal("12345678-1234-1234-1234-123456789012", scope["subscription"]?.ToString());
    }

    [Fact]
    public async Task SetScopeAsync_SetsSubscriptionFromScope()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var bicep = builder.AddBicepTemplateString("test", "param name string").Resource;
        bicep.Scope = AzureBicepResourceScope.CreateForSubscription("12345678-1234-1234-1234-123456789012");

        var scope = new JsonObject();

        await BicepUtilities.SetScopeAsync(scope, bicep, builder.ExecutionContext);

        Assert.Single(scope);
        Assert.Equal("12345678-1234-1234-1234-123456789012", scope["subscription"]?.ToString());
    }

    [Fact]
    public async Task SetScopeAsync_RemovesStaleScopeValues()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var bicep = builder.AddBicepTemplateString("test", "param name string").Resource;
        bicep.Scope = AzureBicepResourceScope.CreateForSubscription("12345678-1234-1234-1234-123456789012");

        var scope = new JsonObject
        {
            ["resourceGroup"] = "old-rg",
            ["tenant"] = "current"
        };

        await BicepUtilities.SetScopeAsync(scope, bicep, builder.ExecutionContext);

        Assert.Single(scope);
        Assert.Equal("12345678-1234-1234-1234-123456789012", scope["subscription"]?.ToString());
    }

    [Fact]
    public async Task SetScopeAsync_SetsTenantFromScope()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var bicep = builder.AddBicepTemplateString("test", "param name string").Resource;
        bicep.Scope = AzureBicepResourceScope.CreateForTenant();

        var scope = new JsonObject();

        await BicepUtilities.SetScopeAsync(scope, bicep, builder.ExecutionContext);

        Assert.Single(scope);
        Assert.Equal("current", scope["tenant"]?.ToString());
    }

    [Fact]
    public async Task SetScopeAsync_SetsNullWhenNoScope()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var bicep = builder.AddBicepTemplateString("test", "param name string").Resource;

        var scope = new JsonObject();

        await BicepUtilities.SetScopeAsync(scope, bicep, builder.ExecutionContext);

        Assert.Single(scope);
        Assert.Null(scope["resourceGroup"]?.AsValue().GetValue<object>());
    }

    [Fact]
    public async Task GetCurrentChecksumAsync_ReturnsNullForMissingParameters()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var bicep = builder.AddBicepTemplateString("test", "param name string").Resource;
        var stateSection = new DeploymentStateSection("test", [], 0);

        var result = await BicepUtilities.GetCurrentChecksumAsync(bicep, stateSection, builder.ExecutionContext, NullLogger.Instance);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetCurrentChecksumAsync_ReturnsNullForInvalidJson()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var bicep = builder.AddBicepTemplateString("test", "param name string").Resource;

        var stateSection = new DeploymentStateSection("test", new JsonObject
        {
            [BicepUtilities.DeploymentStateParametersKey] = "invalid-json"
        }, 0);

        var result = await BicepUtilities.GetCurrentChecksumAsync(bicep, stateSection, builder.ExecutionContext, NullLogger.Instance);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetCurrentChecksumAsync_ReturnsValidChecksumForValidParameters()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var bicep = builder.AddBicepTemplateString("test", "param name string").Resource;
        bicep.Parameters["param1"] = "value1";

        var parameters = new JsonObject
        {
            ["param1"] = new JsonObject { ["value"] = "value1" }
        };

        var stateSection = new DeploymentStateSection("test", new JsonObject
        {
            [BicepUtilities.DeploymentStateParametersKey] = parameters.ToJsonString()
        }, 0);

        var result = await BicepUtilities.GetCurrentChecksumAsync(bicep, stateSection, builder.ExecutionContext, NullLogger.Instance);

        Assert.NotNull(result);
        Assert.NotEmpty(result);
    }

    [Fact]
    public async Task GetCurrentChecksumAsync_UsesCurrentScopeWhenSavedScopeIsMissing()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var bicep = builder.AddBicepTemplateString("test", "param name string")
            .WithParameter("key", "value")
            .Resource;

        var legacyParameters = new JsonObject();
        await BicepUtilities.SetParametersAsync(legacyParameters, bicep, builder.ExecutionContext);
        var legacyChecksum = BicepUtilities.GetChecksum(bicep, legacyParameters, scope: null);

        bicep.Scope = AzureBicepResourceScope.CreateForSubscription("12345678-1234-1234-1234-123456789012");

        var stateSection = new DeploymentStateSection("test", new JsonObject
        {
            [BicepUtilities.DeploymentStateParametersKey] = legacyParameters.ToJsonString()
        }, 0);

        var result = await BicepUtilities.GetCurrentChecksumAsync(bicep, stateSection, builder.ExecutionContext, NullLogger.Instance);

        var currentParameters = new JsonObject();
        var currentScope = new JsonObject();
        await BicepUtilities.SetParametersAsync(currentParameters, bicep, builder.ExecutionContext, skipKnownValues: true);
        await BicepUtilities.SetScopeAsync(currentScope, bicep, builder.ExecutionContext);
        var expected = BicepUtilities.GetChecksum(bicep, currentParameters, currentScope);

        Assert.Equal(expected, result);
        Assert.NotEqual(legacyChecksum, result);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    public async Task GetCurrentChecksumAsync_RejectsRemovedBindingsOnlyWhenRequired(bool requireCurrentBindings, bool removeBinding, bool canReuse)
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var bicep = builder.AddBicepTemplateString("test", "param name string = 'default'")
            .WithParameter("name", "override")
            .Resource;
        bicep.HasLocationParameter = false;
        var cancellationToken = TestContext.Current.CancellationToken;
        var parameters = new JsonObject();
        await BicepUtilities.SetParametersAsync(parameters, bicep, builder.ExecutionContext, cancellationToken: cancellationToken);
        var savedChecksum = BicepUtilities.GetChecksum(bicep, parameters, scope: null);
        var section = new DeploymentStateSection("test", new JsonObject
        {
            [BicepUtilities.DeploymentStateParametersKey] = parameters.ToJsonString()
        }, 0);

        if (removeBinding)
        {
            bicep.Parameters.Remove("name");
        }

        var deploymentContext = requireCurrentBindings ? ProvisioningTestHelpers.CreateTestProvisioningContext() : null;
        var actualChecksum = await BicepUtilities.GetCurrentChecksumAsync(
            bicep, section, builder.ExecutionContext, NullLogger.Instance, deploymentContext, cancellationToken);

        Assert.Equal(canReuse ? savedChecksum : null, actualChecksum);
    }

    [Theory]
    [InlineData("westus", true)]
    [InlineData("eastus", false)]
    public async Task GetCurrentChecksumAsync_UsesCurrentInferredLocationForDeploy(string location, bool canReuse)
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var bicep = builder.AddBicepTemplateString("test", "param location string").Resource;
        var parameters = new JsonObject { ["location"] = new JsonObject { ["value"] = "westus" } };
        var section = new DeploymentStateSection("test", new JsonObject
        {
            [BicepUtilities.DeploymentStateParametersKey] = parameters.ToJsonString()
        }, 0);

        var deploymentContext = ProvisioningTestHelpers.CreateTestProvisioningContext(location: location);
        var actualChecksum = await BicepUtilities.GetCurrentChecksumAsync(
            bicep, section, builder.ExecutionContext, NullLogger.Instance, deploymentContext, TestContext.Current.CancellationToken);

        Assert.Equal(canReuse, BicepUtilities.GetChecksum(bicep, parameters, scope: null) == actualChecksum);
    }

    /// <summary>
    /// Ensures that known parameters are not overwritten when calculating the checksum.
    /// This is important because if these known parameters are overwritten, it means the "roles"
    /// resources will be redeployed every time the app is run.
    /// </summary>
    [Fact]
    public async Task GetCurrentChecksumAsync_DoesNotOverwriteKnownParameters()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var bicep = builder.AddBicepTemplateString("test", "param name string").Resource;
        bicep.Parameters[AzureBicepResource.KnownParameters.PrincipalType] = null;
        bicep.Parameters[AzureBicepResource.KnownParameters.PrincipalId] = null;

        var parameters = new JsonObject
        {
            [AzureBicepResource.KnownParameters.PrincipalType] = new JsonObject { ["value"] = "User" },
            [AzureBicepResource.KnownParameters.PrincipalId] = new JsonObject { ["value"] = "1234" },
        };

        var stateSection = new DeploymentStateSection("test", new JsonObject
        {
            [BicepUtilities.DeploymentStateParametersKey] = parameters.ToJsonString()
        }, 0);

        // Act
        var result = await BicepUtilities.GetCurrentChecksumAsync(bicep, stateSection, builder.ExecutionContext, NullLogger.Instance);

        // Assert
        Assert.NotNull(result);

        // Verify the checksum is the same as using the saved parameters directly.
        var expected = BicepUtilities.GetChecksum(bicep, parameters, scope: null);
        Assert.Equal(expected, result);
    }

    private sealed class ResourceWithConnectionString(string name, string connectionString) :
        Resource(name),
        IResourceWithConnectionString
    {
        public ReferenceExpression ConnectionStringExpression =>
           ReferenceExpression.Create($"{connectionString}");
    }
}
