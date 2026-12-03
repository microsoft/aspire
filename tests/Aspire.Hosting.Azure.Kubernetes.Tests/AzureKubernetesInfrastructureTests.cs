// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREAZURE003
#pragma warning disable ASPIREPIPELINES003

using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure.Kubernetes;
using Aspire.Hosting.Kubernetes;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Tests;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Azure.Tests;

public class AzureKubernetesInfrastructureTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ExistingCluster_DoesNotCreateDefaultWorkloadPool()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        using var builder = AzureKubernetesTestBuilder.Create(output, workspace);
        var aks = builder.AddAzureKubernetesEnvironment("aks")
            .AsExisting(builder.AddParameter("cluster-name"), null);
        var container = builder.AddContainer("myapi", "myimage");

        await using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        Assert.Single(aks.Resource.NodePools);
        Assert.Empty(app.Services.GetRequiredService<DistributedApplicationModel>().Resources.OfType<AksNodePoolResource>());
        Assert.False(container.Resource.HasAnnotationOfType<KubernetesNodePoolAnnotation>());
    }

    [Fact]
    public async Task ExistingCluster_PreservesExplicitAffinity()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        using var builder = AzureKubernetesTestBuilder.Create(output, workspace);
        var aks = builder.AddAzureKubernetesEnvironment("aks")
            .AsExisting(builder.AddParameter("cluster-name"), null);
        var pool = aks.AddNodePool("custom");
        var container = builder.AddContainer("myapi", "myimage").WithNodePool(pool);

        await using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        Assert.Equal(2, aks.Resource.NodePools.Count);
        Assert.True(container.Resource.TryGetLastAnnotation<KubernetesNodePoolAnnotation>(out var affinity));
        Assert.Same(pool.Resource, affinity.NodePool);
    }

    [Fact]
    public async Task ExistingCluster_PreservesWorkloadIdentity()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        using var builder = AzureKubernetesTestBuilder.Create(output, workspace);
        var aks = builder.AddAzureKubernetesEnvironment("aks")
            .AsExisting(builder.AddParameter("cluster-name"), null);
        var identity = builder.AddAzureUserAssignedIdentity("identity");
        builder.AddContainer("myapi", "myimage").WithAzureUserAssignedIdentity(identity);

        await using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        Assert.Same(identity.Resource, Assert.Single(aks.Resource.WorkloadIdentities).Value.IdentityResource);
        var manifest = await AzureManifestUtils.GetManifestWithBicep(aks.Resource);
        await Verify(manifest.BicepText, extension: "bicep");
    }

    [Fact]
    public async Task NoUserPool_CreatesDefaultWorkloadPool()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        using var builder = AzureKubernetesTestBuilder.Create(output, workspace);

        var aks = builder.AddAzureKubernetesEnvironment("aks");

        // No AddNodePool call — only the default system pool exists
        Assert.Single(aks.Resource.NodePools);
        Assert.Equal(AksNodePoolMode.System, aks.Resource.NodePools[0].Mode);

        var container = builder.AddContainer("myapi", "myimage");

        await using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        // Infrastructure should have added a default "workload" user pool
        Assert.Equal(2, aks.Resource.NodePools.Count);
        var workloadPool = aks.Resource.NodePools.First(p => p.Mode is AksNodePoolMode.User);
        Assert.Equal("workload", workloadPool.Name);
        Assert.Null(workloadPool.OsSku);

        // Compute resource should have been auto-assigned to the workload pool
        Assert.True(container.Resource.TryGetLastAnnotation<KubernetesNodePoolAnnotation>(out var affinity));
        Assert.Equal("workload", affinity.NodePool.Name);
    }

    [Fact]
    public async Task ExplicitUserPool_NoDefaultCreated()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        using var builder = AzureKubernetesTestBuilder.Create(output, workspace);

        var aks = builder.AddAzureKubernetesEnvironment("aks");
        var gpuPool = aks.AddNodePool("gpu", "Standard_NC6s_v3", 0, 5);

        var container = builder.AddContainer("myapi", "myimage");

        await using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        // Should NOT create a default pool since one already exists
        Assert.Equal(2, aks.Resource.NodePools.Count); // system + gpu
        Assert.DoesNotContain(aks.Resource.NodePools, p => p.Name == "workload");

        // Unaffinitized compute resource should get assigned to the first user pool
        Assert.True(container.Resource.TryGetLastAnnotation<KubernetesNodePoolAnnotation>(out var affinity));
        Assert.Equal("gpu", affinity.NodePool.Name);
    }

    [Fact]
    public async Task ExplicitAffinity_NotOverridden()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        using var builder = AzureKubernetesTestBuilder.Create(output, workspace);

        var aks = builder.AddAzureKubernetesEnvironment("aks");
        var gpuPool = aks.AddNodePool("gpu", "Standard_NC6s_v3", 0, 5);
        var cpuPool = aks.AddNodePool("cpu", "Standard_D4s_v5", 1, 10);

        var container = builder.AddContainer("myapi", "myimage")
            .WithNodePool(cpuPool);

        await using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        // Explicit affinity should be preserved, not overridden
        Assert.True(container.Resource.TryGetLastAnnotation<KubernetesNodePoolAnnotation>(out var affinity));
        Assert.Equal("cpu", affinity.NodePool.Name);
    }

    [Fact]
    public async Task ComputeResource_GetsDeploymentTargetFromKubernetesInfrastructure()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        using var builder = AzureKubernetesTestBuilder.Create(output, workspace);

        var aks = builder.AddAzureKubernetesEnvironment("aks");
        var container = builder.AddContainer("myapi", "myimage");

        await using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        Assert.True(container.Resource.TryGetLastAnnotation<DeploymentTargetAnnotation>(out var target));
        Assert.NotNull(target.DeploymentTarget);

        // The compute environment should be the Azure K8s environment
        Assert.Same(aks.Resource, target.ComputeEnvironment);

        // CRITICAL: ContainerRegistry must be set on the DeploymentTargetAnnotation
        // so that push steps can resolve the registry endpoint
        Assert.NotNull(target.ContainerRegistry);
        Assert.IsType<AzureContainerRegistryResource>(target.ContainerRegistry);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ExecuteBeforeStartHooksAsync")]
    private static extern Task ExecuteBeforeStartHooksAsync(DistributedApplication app, CancellationToken cancellationToken);

    [Fact]
    public async Task MultiEnv_ResourcesMatchCorrectEnvironment()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        using var builder = AzureKubernetesTestBuilder.Create(output, workspace);

        var registry = builder.AddAzureContainerRegistry("registry");
        var enva = builder.AddAzureKubernetesEnvironment("enva")
            .WithContainerRegistry(registry);
        var envb = builder.AddAzureKubernetesEnvironment("envb")
            .WithContainerRegistry(registry);

        var cache = builder.AddContainer("cache", "redis")
            .WithComputeEnvironment(enva);
        var api = builder.AddContainer("api", "myapi")
            .WithComputeEnvironment(enva);
        var other = builder.AddContainer("other", "myother")
            .WithComputeEnvironment(envb);

        // OwningComputeEnvironment should be set
        Assert.Same(enva.Resource, enva.Resource.KubernetesEnvironment.OwningComputeEnvironment);
        Assert.Same(envb.Resource, envb.Resource.KubernetesEnvironment.OwningComputeEnvironment);
        Assert.True(enva.Resource.TryGetLastAnnotation<KubernetesEnvironmentAnnotation>(out var _));
        Assert.True(envb.Resource.TryGetLastAnnotation<KubernetesEnvironmentAnnotation>(out var _));

        await using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        // cache and api should get DeploymentTargetAnnotation targeting enva
        Assert.True(cache.Resource.TryGetLastAnnotation<DeploymentTargetAnnotation>(out var cacheTarget),
            "cache should have DeploymentTargetAnnotation");
        Assert.Same(enva.Resource, cacheTarget.ComputeEnvironment);

        Assert.True(api.Resource.TryGetLastAnnotation<DeploymentTargetAnnotation>(out var apiTarget),
            "api should have DeploymentTargetAnnotation");
        Assert.Same(enva.Resource, apiTarget.ComputeEnvironment);

        // other should get DeploymentTargetAnnotation targeting envb
        Assert.True(other.Resource.TryGetLastAnnotation<DeploymentTargetAnnotation>(out var otherTarget),
            "other should have DeploymentTargetAnnotation");
        Assert.Same(envb.Resource, otherTarget.ComputeEnvironment);
    }

    [Fact]
    public async Task KubernetesPipelineStepsFlowThroughAksEnvironment()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var reporter = new TestPipelineActivityReporter(output);
        using var builder = AzureKubernetesTestBuilder.Create(
            output,
            workspace,
            step: WellKnownPipelineSteps.Diagnostics,
            activityReporter: reporter);

        builder.AddAzureKubernetesEnvironment("aks");
        builder.AddContainer("api", "myimage")
            .WithHttpEndpoint(targetPort: 8080);

        await using var app = builder.Build();
        await app.RunAsync();

        var logs = reporter.LoggedMessages
            .Where(s => s.StepTitle == "diagnostics")
            .Select(s => s.Message)
            .ToList();

        Assert.Contains(logs, msg => msg.Contains("publish-aks"));
        Assert.Contains(logs, msg => msg.Contains("prepare-aks"));
        Assert.Contains(logs, msg => msg.Contains("helm-deploy-aks"));
        Assert.Contains(logs, msg => msg.Contains("aks-get-credentials-aks"));
        Assert.DoesNotContain(logs, msg => msg.Contains("aks-k8s"));
    }

    [Fact]
    public async Task CrossGroupRegistryRoleProvisioningPrecedesHelmDeployment()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var reporter = new TestPipelineActivityReporter(output);
        using var builder = AzureKubernetesTestBuilder.Create(
            output, workspace, step: WellKnownPipelineSteps.Diagnostics, activityReporter: reporter);
        var registry = builder.AddAzureContainerRegistry("registry").PublishAsExisting("existingacr", "registry-rg");
        builder.AddAzureKubernetesEnvironment("aks").WithContainerRegistry(registry);
        builder.AddContainer("api", "myimage").WithHttpEndpoint(targetPort: 8080);

        await using var app = builder.Build();
        await app.RunAsync();

        var diagnostics = string.Join('\n', reporter.LoggedMessages
            .Where(message => message.StepTitle == "diagnostics")
            .Select(message => message.Message))
            .TrimEnd('\r', '\n') + '\n';
        var lines = diagnostics.Split('\n').Select(line => line.Trim()).ToList();
        Assert.Equal(
            "Direct dependencies: create-provisioning-context, provision-aks-control-plane-identity, provision-aks-control-plane-identity-roles-aks-kubelet-identity, provision-aks-kubelet-identity, provision-aks-kubelet-identity-roles-registry",
            GetDirectDependencies(lines, "provision-aks"));
        Assert.Equal(
            "Direct dependencies: create-provisioning-context, provision-aks-kubelet-identity, provision-registry",
            GetDirectDependencies(lines, "provision-aks-kubelet-identity-roles-registry"));
        await Verify(diagnostics, "txt");
    }

    [Fact]
    public async Task DestroyPipelineFetchesCredentialsBeforeClusterCleanupAndDeletesAzureLast()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var reporter = new TestPipelineActivityReporter(output);
        using var builder = AzureKubernetesTestBuilder.Create(
            output,
            workspace,
            step: WellKnownPipelineSteps.Diagnostics,
            activityReporter: reporter);

        var aks = builder.AddAzureKubernetesEnvironment("aks");
        aks.AddHelmChart("podinfo", "oci://ghcr.io/stefanprodan/charts/podinfo", "6.7.1")
            .WithDestroy();
        aks.AddCertManager("cert-manager")
            .AddIssuer("letsencrypt");
        builder.AddContainer("api", "myimage")
            .WithHttpEndpoint(targetPort: 8080);

        await using var app = builder.Build();
        await app.RunAsync();

        var diagnosticLines = reporter.LoggedMessages
            .Where(s => s.StepTitle == "diagnostics")
            .Select(s => s.Message)
            .SelectMany(message => message.Split('\n'))
            .Select(line => line.Trim())
            .ToList();

        Assert.Equal(
            "Direct dependencies: destroy-prereq",
            GetDirectDependencies(diagnosticLines, "aks-get-credentials-for-destroy-aks"));
        Assert.Equal(
            "Direct dependencies: aks-get-credentials-for-destroy-aks, destroy-prereq",
            GetDirectDependencies(diagnosticLines, "destroy-helm-aks"));
        Assert.Equal(
            "Direct dependencies: aks-get-credentials-for-destroy-aks",
            GetDirectDependencies(diagnosticLines, "helm-uninstall-aks"));
        Assert.Equal(
            "Direct dependencies: aks-get-credentials-for-destroy-aks, cm-issuer-delete-letsencrypt, destroy-prereq",
            GetDirectDependencies(diagnosticLines, "helm-uninstall-cert-manager-chart"));
        Assert.Equal(
            "Direct dependencies: aks-get-credentials-for-destroy-aks, destroy-prereq",
            GetDirectDependencies(diagnosticLines, "helm-uninstall-podinfo"));
        Assert.Equal(
            "Direct dependencies: aks-get-credentials-for-destroy-aks, destroy-prereq",
            GetDirectDependencies(diagnosticLines, "cm-issuer-delete-letsencrypt"));
        Assert.Equal(
            "Direct dependencies: cm-issuer-delete-letsencrypt, destroy-helm-aks, destroy-prereq, helm-uninstall-cert-manager-chart, helm-uninstall-podinfo",
            GetDirectDependencies(diagnosticLines, "destroy-azure-azure-environment"));
    }

    [Fact]
    public async Task DestroyRetryAfterExternalChartCleanupStillReachesAzureDeletion()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var stateManager = new InMemoryDeploymentStateManager();
        stateManager.SetSection("Azure", new JsonObject
        {
            ["ResourceGroup"] = "app-resource-group",
            ["SubscriptionId"] = "00000000-1111-2222-3333-444444444444"
        });
        stateManager.SetSection("Azure:Deployments:aks", new JsonObject
        {
            ["Outputs"] = new JsonObject
            {
                ["id"] = new JsonObject
                {
                    ["type"] = "String",
                    ["value"] = "/subscriptions/00000000-5555-6666-7777-888888888888/" +
                        "resourceGroups/cluster-resource-group/providers/Microsoft.ContainerService/" +
                        "managedClusters/aks-physical-name"
                },
                ["name"] = new JsonObject
                {
                    ["type"] = "String",
                    ["value"] = "aks-physical-name"
                }
            }.ToJsonString(),
            ["Scope"] = new JsonObject
            {
                ["resourceGroup"] = "cluster-resource-group",
                ["subscription"] = "00000000-5555-6666-7777-888888888888"
            }.ToJsonString()
        });
        stateManager.SetSection("HelmChart:aks:podinfo", new JsonObject
        {
            ["ReleaseName"] = "podinfo",
            ["Namespace"] = "podinfo"
        });

        var uninstallCount = 0;
        var fakeHelm = new FakeHelmRunner
        {
            CommandResultFactory = arguments =>
            {
                if (!arguments.StartsWith("uninstall podinfo ", StringComparison.OrdinalIgnoreCase))
                {
                    return (0, null);
                }

                if (Interlocked.Increment(ref uninstallCount) == 1 ||
                    arguments.Contains(" --ignore-not-found", StringComparison.Ordinal))
                {
                    return (0, null);
                }

                // Helm reports a missing release in this form after the first destroy removed it.
                return (1, "Error: uninstall: Release not loaded: podinfo: release: not found");
            }
        };

        async Task<TestPipelineActivityReporter> RunDestroyAsync()
        {
            var reporter = new TestPipelineActivityReporter(output);
            using var builder = AzureKubernetesTestBuilder.Create(
                output,
                workspace,
                step: WellKnownPipelineSteps.Destroy,
                deploymentStateManager: stateManager,
                activityReporter: reporter,
                helmRunner: fakeHelm);
            builder.Services.Configure<PipelineOptions>(o => o.SkipConfirmation = true);

            var aks = builder.AddAzureKubernetesEnvironment("aks");
            aks.Resource.AzCliPathResolverForTesting = () => "/fake/az";
            aks.Resource.AzCommandRunnerForTesting = (_, _, _) => Task.FromResult(
                new AzureKubernetesEnvironmentResource.AzCommandResult(0, "apiVersion: v1", string.Empty));
            aks.AddHelmChart("podinfo", "oci://example.com/chart", "1.0.0")
                .WithDestroy();

            // Force the real Azure destroy step to fail after its Kubernetes prerequisites.
            // The retry must reach this same failure instead of being blocked by the now-missing release.
            builder.Services.RemoveAll<ITokenCredentialProvider>();

            await using var app = builder.Build();
            await app.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));
            return reporter;
        }

        var firstReporter = await RunDestroyAsync();
        var chartStateAfterFirstDestroy = await stateManager.AcquireSectionAsync(
            "HelmChart:aks:podinfo",
            TestContext.Current.CancellationToken);

        Assert.Empty(chartStateAfterFirstDestroy.Data);
        Assert.StartsWith(
            "Step 'destroy-azure-azure-environment' failed:",
            firstReporter.CompletionMessage,
            StringComparison.Ordinal);

        var retryReporter = await RunDestroyAsync();

        Assert.Equal(1, uninstallCount);
        Assert.All(
            fakeHelm.Arguments.Where(arguments => arguments.StartsWith("uninstall", StringComparison.OrdinalIgnoreCase)),
            arguments => Assert.Contains(" --ignore-not-found", arguments, StringComparison.Ordinal));
        Assert.Equal(
            ["destroy-azure-azure-environment", "destroy-prereq"],
            retryReporter.CreatedSteps
                .Where(step => step.Contains("destroy", StringComparison.Ordinal) ||
                    step.StartsWith("helm-uninstall-", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal));
        Assert.StartsWith(
            "Step 'destroy-azure-azure-environment' failed:",
            retryReporter.CompletionMessage,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task DestroyPipelineUsesMatchingCredentialsForEachAksEnvironment()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var reporter = new TestPipelineActivityReporter(output);
        using var builder = AzureKubernetesTestBuilder.Create(
            output,
            workspace,
            step: WellKnownPipelineSteps.Diagnostics,
            activityReporter: reporter);

        var east = builder.AddAzureKubernetesEnvironment("east");
        var west = builder.AddAzureKubernetesEnvironment("west");
        builder.AddContainer("east-api", "myimage")
            .WithComputeEnvironment(east);
        builder.AddContainer("west-api", "myimage")
            .WithComputeEnvironment(west);

        await using var app = builder.Build();
        await app.RunAsync();

        var diagnosticLines = reporter.LoggedMessages
            .Where(s => s.StepTitle == "diagnostics")
            .Select(s => s.Message)
            .SelectMany(message => message.Split('\n'))
            .Select(line => line.Trim())
            .ToList();

        Assert.Equal(
            "Direct dependencies: aks-get-credentials-for-destroy-east, destroy-prereq",
            GetDirectDependencies(diagnosticLines, "destroy-helm-east"));
        Assert.Equal(
            "Direct dependencies: aks-get-credentials-for-destroy-west, destroy-prereq",
            GetDirectDependencies(diagnosticLines, "destroy-helm-west"));
        Assert.Equal(
            "Direct dependencies: aks-get-credentials-for-destroy-east",
            GetDirectDependencies(diagnosticLines, "helm-uninstall-east"));
        Assert.Equal(
            "Direct dependencies: aks-get-credentials-for-destroy-west",
            GetDirectDependencies(diagnosticLines, "helm-uninstall-west"));
        Assert.Equal(
            "Direct dependencies: destroy-helm-east, destroy-helm-west, destroy-prereq",
            GetDirectDependencies(diagnosticLines, "destroy-azure-azure-environment"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("app-resource-group")]
    public async Task DestroyPipelineUsesPersistedClusterIdentityInsteadOfModuleScope(string? moduleResourceGroup)
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var stateManager = new InMemoryDeploymentStateManager();
        stateManager.SetSection("Azure", new JsonObject
        {
            ["ResourceGroup"] = "app-resource-group",
            ["SubscriptionId"] = "00000000-1111-2222-3333-444444444444"
        });
        stateManager.SetSection("Azure:Deployments:aks", new JsonObject
        {
            ["Outputs"] = new JsonObject
            {
                ["id"] = new JsonObject
                {
                    ["type"] = "String",
                    ["value"] = "/subscriptions/00000000-5555-6666-7777-888888888888/resourceGroups/cluster-resource-group/providers/Microsoft.ContainerService/managedClusters/aks-physical-name"
                },
                ["name"] = new JsonObject
                {
                    ["type"] = "String",
                    ["value"] = "aks-physical-name"
                }
            }.ToJsonString(),
            ["Scope"] = new JsonObject
            {
                ["resourceGroup"] = moduleResourceGroup,
                ["subscription"] = "00000000-1111-2222-3333-444444444444"
            }.ToJsonString()
        });
        stateManager.SetSection("Helm:aks", new JsonObject
        {
            ["ReleaseName"] = "aks",
            ["Namespace"] = "default"
        });
        var azArguments = new List<string>();
        var fakeHelm = new FakeHelmRunner();

        using var builder = AzureKubernetesTestBuilder.Create(
            output,
            workspace,
            step: WellKnownPipelineSteps.Destroy,
            deploymentStateManager: stateManager,
            helmRunner: fakeHelm);
        builder.Services.Configure<PipelineOptions>(o => o.SkipConfirmation = true);
        var aks = builder.AddAzureKubernetesEnvironment("aks");
        aks.Resource.AzCliPathResolverForTesting = () => "/fake/az";
        aks.Resource.AzCommandRunnerForTesting = (_, arguments, _) =>
        {
            azArguments.Add(arguments);
            return Task.FromResult(new AzureKubernetesEnvironmentResource.AzCommandResult(
                0,
                "apiVersion: v1",
                string.Empty));
        };

        // Keep the test on the real destroy target while excluding the final ARM deletion,
        // which has separate coverage and would require Azure credentials.
        var azureEnvironment = builder.Resources.OfType<AzureEnvironmentResource>().Single();
        azureEnvironment.Annotations.Add(new PipelineConfigurationAnnotation(context =>
        {
            var destroyAzureStep = context.GetSteps(azureEnvironment)
                .Single(step => step.Name == $"destroy-azure-{azureEnvironment.Name}");
            destroyAzureStep.RequiredBySteps.Remove(WellKnownPipelineSteps.Destroy);
            return Task.CompletedTask;
        }));

        await using var app = builder.Build();
        await app.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(
            [
                "resource list --resource-group \"cluster-resource-group\" --resource-type Microsoft.ContainerService/managedClusters " +
                "--name \"aks-physical-name\" --query [0].id -o tsv --subscription \"00000000-5555-6666-7777-888888888888\"",
                "aks get-credentials --resource-group \"cluster-resource-group\" --name \"aks-physical-name\" --file - " +
                "--subscription \"00000000-5555-6666-7777-888888888888\""
            ],
            azArguments);
        Assert.Empty(aks.Resource.Outputs);
        Assert.NotNull(aks.Resource.KubernetesEnvironment.KubeConfigPath);
        Assert.Equal(
            ["version --short", $"uninstall aks --namespace default --ignore-not-found --kubeconfig \"{aks.Resource.KubernetesEnvironment.KubeConfigPath}\""],
            fakeHelm.Arguments);
    }

    [Fact]
    public async Task DestroyPipelineUsesPersistedAksResourceIdWhenScopeIsAbsent()
    {
        const string clusterSubscriptionId = "00000000-5555-6666-7777-888888888888";
        const string clusterResourceGroup = "cluster-resource-group";
        const string clusterName = "aks-physical-name";
        using var workspace = TemporaryWorkspace.Create(output);
        var stateManager = new InMemoryDeploymentStateManager();
        stateManager.SetSection("Azure", new JsonObject
        {
            ["ResourceGroup"] = "current-app-resource-group",
            ["SubscriptionId"] = "00000000-1111-2222-3333-444444444444"
        });
        stateManager.SetSection("Azure:Deployments:aks", new JsonObject
        {
            ["Outputs"] = new JsonObject
            {
                ["id"] = new JsonObject
                {
                    ["type"] = "String",
                    ["value"] = $"/subscriptions/{clusterSubscriptionId}/resourceGroups/{clusterResourceGroup}/providers/Microsoft.ContainerService/managedClusters/{clusterName}"
                }
            }.ToJsonString()
        });
        stateManager.SetSection("Helm:aks", new JsonObject
        {
            ["ReleaseName"] = "aks",
            ["Namespace"] = "default"
        });
        var azArguments = new List<string>();
        var fakeHelm = new FakeHelmRunner();

        using var builder = AzureKubernetesTestBuilder.Create(
            output,
            workspace,
            step: WellKnownPipelineSteps.Destroy,
            deploymentStateManager: stateManager,
            helmRunner: fakeHelm);
        builder.Services.Configure<PipelineOptions>(o => o.SkipConfirmation = true);
        var aks = builder.AddAzureKubernetesEnvironment("aks");

        // A fresh destroy does not run provisioning, so resolving either reference would wait
        // indefinitely. Compatibility state without Scope must use the persisted resource ID.
        aks.Resource.Scope = new AzureBicepResourceScope(
            aks.Resource.NameOutputReference,
            aks.Resource.Id);
        aks.Resource.AzCliPathResolverForTesting = () => "/fake/az";
        aks.Resource.AzCommandRunnerForTesting = (_, arguments, _) =>
        {
            azArguments.Add(arguments);
            return Task.FromResult(new AzureKubernetesEnvironmentResource.AzCommandResult(
                0,
                "apiVersion: v1",
                string.Empty));
        };

        var azureEnvironment = builder.Resources.OfType<AzureEnvironmentResource>().Single();
        azureEnvironment.Annotations.Add(new PipelineConfigurationAnnotation(context =>
        {
            var destroyAzureStep = context.GetSteps(azureEnvironment)
                .Single(step => step.Name == $"destroy-azure-{azureEnvironment.Name}");
            destroyAzureStep.RequiredBySteps.Remove(WellKnownPipelineSteps.Destroy);
            return Task.CompletedTask;
        }));

        await using var app = builder.Build();
        await app.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(
            [
                $"resource list --resource-group \"{clusterResourceGroup}\" --resource-type Microsoft.ContainerService/managedClusters " +
                $"--name \"{clusterName}\" --query [0].id -o tsv --subscription \"{clusterSubscriptionId}\"",
                $"aks get-credentials --resource-group \"{clusterResourceGroup}\" --name \"{clusterName}\" --file - " +
                $"--subscription \"{clusterSubscriptionId}\""
            ],
            azArguments);
        Assert.Empty(aks.Resource.Outputs);
        Assert.NotNull(aks.Resource.KubernetesEnvironment.KubeConfigPath);
        Assert.Equal(
            ["version --short", $"uninstall aks --namespace default --ignore-not-found --kubeconfig \"{aks.Resource.KubernetesEnvironment.KubeConfigPath}\""],
            fakeHelm.Arguments);
    }

    [Fact]
    public async Task DestroyPipelineSkipsClusterCleanupWhenAksDeploymentStateHasNoIdentity()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var stateManager = new InMemoryDeploymentStateManager();
        stateManager.SetSection("Azure:Deployments:aks", new JsonObject
        {
            ["Location"] = "westus2"
        });
        stateManager.SetSection("Helm:aks", new JsonObject
        {
            ["ReleaseName"] = "same-name-as-ambient-release",
            ["Namespace"] = "default"
        });

        var reporter = new TestPipelineActivityReporter(output);
        using var builder = AzureKubernetesTestBuilder.Create(
            output,
            workspace,
            step: WellKnownPipelineSteps.Destroy,
            deploymentStateManager: stateManager,
            activityReporter: reporter);
        builder.Services.Configure<PipelineOptions>(o => o.SkipConfirmation = true);
        var aks = builder.AddAzureKubernetesEnvironment("aks");
        aks.Resource.AzCliPathResolverForTesting = () =>
            throw new InvalidOperationException("The Azure CLI must not run for incomplete deployment state.");

        await using var app = builder.Build();
        await app.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(
            ["destroy", "destroy-azure-azure-environment", "destroy-prereq"],
            reporter.CreatedSteps
                .Where(step => step.Contains("destroy", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal));
        Assert.Contains(
            reporter.CompletedSteps,
            step => step is ("destroy-azure-azure-environment", _, CompletionState.Completed));
        Assert.Null(aks.Resource.KubernetesEnvironment.KubeConfigPath);
    }

    [Fact]
    public async Task DestroyPipelineSkipsClusterCleanupWhenPersistedAksIdentityHasNoKubernetesCleanupState()
    {
        const string subscriptionId = "00000000-5555-6666-7777-888888888888";
        const string resourceGroup = "cluster-resource-group";
        const string clusterName = "aks-physical-name";

        using var workspace = TemporaryWorkspace.Create(output);
        var stateManager = new InMemoryDeploymentStateManager();
        stateManager.SetSection("Azure:Deployments:aks", new JsonObject
        {
            ["Outputs"] = new JsonObject
            {
                ["id"] = new JsonObject
                {
                    ["type"] = "String",
                    ["value"] = $"/subscriptions/{subscriptionId}/resourceGroups/{resourceGroup}/providers/Microsoft.ContainerService/managedClusters/{clusterName}"
                }
            }.ToJsonString()
        });

        var reporter = new TestPipelineActivityReporter(output);
        using var builder = AzureKubernetesTestBuilder.Create(
            output,
            workspace,
            step: WellKnownPipelineSteps.Destroy,
            deploymentStateManager: stateManager,
            activityReporter: reporter);
        builder.Services.Configure<PipelineOptions>(o => o.SkipConfirmation = true);

        var aks = builder.AddAzureKubernetesEnvironment("aks");
        aks.Resource.AzCliPathResolverForTesting = () =>
            throw new InvalidOperationException("The Azure CLI must not run when no Kubernetes cleanup state was persisted.");
        aks.AddHelmChart("same-name-as-ambient-release", "oci://example.com/chart", "1.0.0")
            .WithDestroy();

        await using var app = builder.Build();
        await app.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(
            ["destroy", "destroy-azure-azure-environment", "destroy-prereq"],
            reporter.CreatedSteps
                .Where(step => step.Contains("destroy", StringComparison.Ordinal) ||
                    step.StartsWith("helm-uninstall-", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal));
        Assert.Contains(
            reporter.CompletedSteps,
            step => step is ("destroy-azure-azure-environment", _, CompletionState.Completed));
        Assert.Null(aks.Resource.KubernetesEnvironment.KubeConfigPath);
    }

    [Fact]
    public async Task DestroyPipelineSkipsClusterCleanupForNeverDeployedAksEnvironment()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var reporter = new TestPipelineActivityReporter(output);
        var stateManager = new InMemoryDeploymentStateManager();
        stateManager.SetSection("Sentinel", new JsonObject { ["Value"] = "cleared-by-destroy" });
        using var builder = AzureKubernetesTestBuilder.Create(
            output,
            workspace,
            step: WellKnownPipelineSteps.Destroy,
            deploymentStateManager: stateManager,
            activityReporter: reporter);
        builder.Services.Configure<PipelineOptions>(o => o.SkipConfirmation = true);

        var aks = builder.AddAzureKubernetesEnvironment("aks");
        aks.AddHelmChart("same-name-as-ambient-release", "oci://example.com/chart", "1.0.0")
            .WithDestroy();

        await using var app = builder.Build();
        await app.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(
            ["destroy", "destroy-azure-azure-environment", "destroy-prereq"],
            reporter.CreatedSteps
                .Where(step => step.Contains("destroy", StringComparison.Ordinal) ||
                    step.StartsWith("helm-uninstall-", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal));
        var sentinelState = await stateManager.AcquireSectionAsync(
            "Sentinel",
            TestContext.Current.CancellationToken);
        Assert.Empty(sentinelState.Data);
        Assert.Null(aks.Resource.KubernetesEnvironment.KubeConfigPath);
    }

    [Fact]
    public async Task DirectAzureDestroySkipsClusterCleanupWithoutPersistedAksIdentity()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var reporter = new TestPipelineActivityReporter(output);
        var stateManager = new InMemoryDeploymentStateManager();
        stateManager.SetSection("Azure:Deployments:aks", new JsonObject
        {
            ["Location"] = "westus2"
        });
        using var builder = AzureKubernetesTestBuilder.Create(
            output,
            workspace,
            step: "destroy-azure-azure-environment",
            deploymentStateManager: stateManager,
            activityReporter: reporter);
        builder.Services.Configure<PipelineOptions>(o => o.SkipConfirmation = true);

        var aks = builder.AddAzureKubernetesEnvironment("aks");
        aks.AddHelmChart("same-name-as-ambient-release", "oci://example.com/chart", "1.0.0")
            .WithDestroy();

        await using var app = builder.Build();
        await app.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(
            ["destroy-azure-azure-environment", "destroy-prereq"],
            reporter.CreatedSteps
                .Where(step => step.Contains("destroy", StringComparison.Ordinal) ||
                    step.StartsWith("helm-uninstall-", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal));
        Assert.Contains(
            reporter.CompletedSteps,
            step => step is ("destroy-azure-azure-environment", _, CompletionState.Completed));
        Assert.Null(aks.Resource.KubernetesEnvironment.KubeConfigPath);
    }

    [Fact]
    public async Task DirectAzureDestroySkipsClusterCleanupWhenPersistedAksIdentityHasNoKubernetesCleanupState()
    {
        const string subscriptionId = "00000000-5555-6666-7777-888888888888";
        const string resourceGroup = "cluster-resource-group";
        const string clusterName = "aks-physical-name";

        using var workspace = TemporaryWorkspace.Create(output);
        var reporter = new TestPipelineActivityReporter(output);
        var stateManager = new InMemoryDeploymentStateManager();
        stateManager.SetSection("Azure:Deployments:aks", new JsonObject
        {
            ["Outputs"] = new JsonObject
            {
                ["id"] = new JsonObject
                {
                    ["type"] = "String",
                    ["value"] = $"/subscriptions/{subscriptionId}/resourceGroups/{resourceGroup}/providers/Microsoft.ContainerService/managedClusters/{clusterName}"
                }
            }.ToJsonString()
        });

        using var builder = AzureKubernetesTestBuilder.Create(
            output,
            workspace,
            step: "destroy-azure-azure-environment",
            deploymentStateManager: stateManager,
            activityReporter: reporter);
        builder.Services.Configure<PipelineOptions>(o => o.SkipConfirmation = true);

        var aks = builder.AddAzureKubernetesEnvironment("aks");
        aks.Resource.AzCliPathResolverForTesting = () =>
            throw new InvalidOperationException("The Azure CLI must not run when no Kubernetes cleanup state was persisted.");
        aks.AddHelmChart("same-name-as-ambient-release", "oci://example.com/chart", "1.0.0")
            .WithDestroy();

        await using var app = builder.Build();
        await app.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(
            ["destroy-azure-azure-environment", "destroy-prereq"],
            reporter.CreatedSteps
                .Where(step => step.Contains("destroy", StringComparison.Ordinal) ||
                    step.StartsWith("helm-uninstall-", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal));
        Assert.Contains(
            reporter.CompletedSteps,
            step => step is ("destroy-azure-azure-environment", _, CompletionState.Completed));
        Assert.Null(aks.Resource.KubernetesEnvironment.KubeConfigPath);
    }

    [Theory]
    [InlineData(0, "", "")]
    [InlineData(3, "", "(ResourceGroupNotFound) Resource group 'cluster-resource-group' could not be found.")]
    public async Task DirectAzureDestroySkipsClusterCleanupWhenPersistedAksNoLongerExists(
        int resourceQueryExitCode,
        string resourceQueryOutput,
        string resourceQueryError)
    {
        const string subscriptionId = "00000000-5555-6666-7777-888888888888";
        const string resourceGroup = "cluster-resource-group";
        const string clusterName = "deleted-aks";
        using var workspace = TemporaryWorkspace.Create(output);
        var reporter = new TestPipelineActivityReporter(output);
        var stateManager = new InMemoryDeploymentStateManager();
        stateManager.SetSection("Azure:Deployments:aks", new JsonObject
        {
            ["Outputs"] = new JsonObject
            {
                ["id"] = new JsonObject
                {
                    ["type"] = "String",
                    ["value"] = $"/subscriptions/{subscriptionId}/resourceGroups/{resourceGroup}/providers/Microsoft.ContainerService/managedClusters/{clusterName}"
                }
            }.ToJsonString()
        });
        stateManager.SetSection("Helm:aks", new JsonObject
        {
            ["ReleaseName"] = "same-name-as-ambient-release",
            ["Namespace"] = "default"
        });
        var fakeHelm = new FakeHelmRunner { ThrowOnVersion = true };
        var azArguments = new List<string>();

        using var builder = AzureKubernetesTestBuilder.Create(
            output,
            workspace,
            step: "destroy-azure-azure-environment",
            deploymentStateManager: stateManager,
            activityReporter: reporter,
            helmRunner: fakeHelm);
        builder.Services.Configure<PipelineOptions>(o => o.SkipConfirmation = true);

        var aks = builder.AddAzureKubernetesEnvironment("aks");
        aks.Resource.AzCliPathResolverForTesting = () => "/fake/az";
        aks.Resource.AzCommandRunnerForTesting = (_, arguments, _) =>
        {
            azArguments.Add(arguments);
            return Task.FromResult(new AzureKubernetesEnvironmentResource.AzCommandResult(
                resourceQueryExitCode,
                resourceQueryOutput,
                resourceQueryError));
        };
        aks.AddHelmChart("same-name-as-ambient-release", "oci://example.com/chart", "1.0.0")
            .WithDestroy();

        await using var app = builder.Build();
        await app.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(
            [
                $"resource list --resource-group \"{resourceGroup}\" --resource-type Microsoft.ContainerService/managedClusters " +
                $"--name \"{clusterName}\" --query [0].id -o tsv --subscription \"{subscriptionId}\""
            ],
            azArguments);
        Assert.False(fakeHelm.WasUninstallCalled);
        Assert.False(fakeHelm.WasVersionCalled);
        Assert.Contains(
            reporter.CompletedSteps,
            step => step is ("destroy-azure-azure-environment", _, CompletionState.Completed));
        Assert.Null(aks.Resource.KubernetesEnvironment.KubeConfigPath);
        Assert.True(aks.Resource.KubernetesEnvironment.SkipDestroyCleanup);
    }

    [Fact]
    public async Task DirectMainHelmUninstallSkipsAbsentClusterWithoutResolvingParameterBackedAnnotations()
    {
        const string subscriptionId = "00000000-5555-6666-7777-888888888888";
        const string resourceGroup = "cluster-resource-group";
        const string clusterName = "deleted-aks";
        using var workspace = TemporaryWorkspace.Create(output);
        var reporter = new TestPipelineActivityReporter(output);
        var stateManager = new InMemoryDeploymentStateManager();
        stateManager.SetSection("Azure:Deployments:aks", new JsonObject
        {
            ["Outputs"] = new JsonObject
            {
                ["id"] = new JsonObject
                {
                    ["type"] = "String",
                    ["value"] = $"/subscriptions/{subscriptionId}/resourceGroups/{resourceGroup}/providers/Microsoft.ContainerService/managedClusters/{clusterName}"
                }
            }.ToJsonString()
        });
        var fakeHelm = new FakeHelmRunner { ThrowOnVersion = true };
        var azArguments = new List<string>();

        using var builder = AzureKubernetesTestBuilder.Create(
            output,
            workspace,
            step: "helm-uninstall-aks",
            deploymentStateManager: stateManager,
            activityReporter: reporter,
            helmRunner: fakeHelm);

        var releaseParameter = builder.AddParameter("helm-release");
        var namespaceParameter = builder.AddParameter("helm-namespace");
        var aks = builder.AddAzureKubernetesEnvironment("aks");
        aks.Resource.KubernetesEnvironment.Annotations.Add(
            new HelmReleaseNameAnnotation(ReferenceExpression.Create($"{releaseParameter.Resource}")));
        aks.Resource.KubernetesEnvironment.Annotations.Add(
            new KubernetesNamespaceAnnotation(ReferenceExpression.Create($"{namespaceParameter.Resource}")));
        aks.Resource.AzCliPathResolverForTesting = () => "/fake/az";
        aks.Resource.AzCommandRunnerForTesting = (_, arguments, _) =>
        {
            azArguments.Add(arguments);
            return Task.FromResult(new AzureKubernetesEnvironmentResource.AzCommandResult(
                0,
                string.Empty,
                string.Empty));
        };

        await using var app = builder.Build();
        await app.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(
            [
                $"resource list --resource-group \"{resourceGroup}\" --resource-type Microsoft.ContainerService/managedClusters " +
                $"--name \"{clusterName}\" --query [0].id -o tsv --subscription \"{subscriptionId}\""
            ],
            azArguments);
        Assert.Equal(
            ["aks-get-credentials-for-destroy-aks", "destroy-prereq", "helm-uninstall-aks"],
            reporter.CreatedSteps
                .Where(step => step.Contains("destroy", StringComparison.Ordinal) ||
                    step.StartsWith("helm-uninstall-", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal));
        Assert.False(fakeHelm.WasUninstallCalled);
        Assert.False(fakeHelm.WasVersionCalled);
        Assert.Contains(
            reporter.CompletedSteps,
            step => step is ("pipeline-execution", "Completed successfully", CompletionState.Completed));
        Assert.Null(aks.Resource.KubernetesEnvironment.KubeConfigPath);
        Assert.True(aks.Resource.KubernetesEnvironment.SkipDestroyCleanup);
    }

    [Fact]
    public async Task DirectMainHelmUninstallSkipsAbsentClusterWithoutResolvingProvisioningBackedAnnotations()
    {
        const string subscriptionId = "00000000-5555-6666-7777-888888888888";
        const string resourceGroup = "cluster-resource-group";
        const string clusterName = "deleted-aks";
        using var workspace = TemporaryWorkspace.Create(output);
        var reporter = new TestPipelineActivityReporter(output);
        var stateManager = new InMemoryDeploymentStateManager();
        stateManager.SetSection("Azure:Deployments:aks", new JsonObject
        {
            ["Outputs"] = new JsonObject
            {
                ["id"] = new JsonObject
                {
                    ["type"] = "String",
                    ["value"] = $"/subscriptions/{subscriptionId}/resourceGroups/{resourceGroup}/providers/Microsoft.ContainerService/managedClusters/{clusterName}"
                }
            }.ToJsonString()
        });
        var fakeHelm = new FakeHelmRunner { ThrowOnVersion = true };
        var azArguments = new List<string>();

        using var builder = AzureKubernetesTestBuilder.Create(
            output,
            workspace,
            step: "helm-uninstall-aks",
            deploymentStateManager: stateManager,
            activityReporter: reporter,
            helmRunner: fakeHelm);

        var aks = builder.AddAzureKubernetesEnvironment("aks");
        // A direct cleanup never provisions the AKS resource, so resolving this output would wait
        // indefinitely on ProvisioningTaskCompletionSource if the absent-cluster no-op ran too late.
        aks.Resource.KubernetesEnvironment.Annotations.Add(
            new HelmReleaseNameAnnotation(ReferenceExpression.Create($"{aks.Resource.NameOutputReference}")));
        aks.Resource.AzCliPathResolverForTesting = () => "/fake/az";
        aks.Resource.AzCommandRunnerForTesting = (_, arguments, _) =>
        {
            azArguments.Add(arguments);
            return Task.FromResult(new AzureKubernetesEnvironmentResource.AzCommandResult(
                0,
                string.Empty,
                string.Empty));
        };

        await using var app = builder.Build();
        await app.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(
            [
                $"resource list --resource-group \"{resourceGroup}\" --resource-type Microsoft.ContainerService/managedClusters " +
                $"--name \"{clusterName}\" --query [0].id -o tsv --subscription \"{subscriptionId}\""
            ],
            azArguments);
        Assert.Equal(
            ["aks-get-credentials-for-destroy-aks", "destroy-prereq", "helm-uninstall-aks"],
            reporter.CreatedSteps
                .Where(step => step.Contains("destroy", StringComparison.Ordinal) ||
                    step.StartsWith("helm-uninstall-", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal));
        Assert.False(fakeHelm.WasUninstallCalled);
        Assert.False(fakeHelm.WasVersionCalled);
        Assert.Contains(
            reporter.CompletedSteps,
            step => step is ("pipeline-execution", "Completed successfully", CompletionState.Completed));
        Assert.Null(aks.Resource.KubernetesEnvironment.KubeConfigPath);
        Assert.True(aks.Resource.KubernetesEnvironment.SkipDestroyCleanup);
    }

    [Fact]
    public async Task DirectMainHelmUninstallUsesPersistedAksCredentials()
    {
        const string subscriptionId = "00000000-5555-6666-7777-888888888888";
        const string resourceGroup = "cluster-resource-group";
        const string clusterName = "aks-physical-name";
        using var workspace = TemporaryWorkspace.Create(output);
        var stateManager = new InMemoryDeploymentStateManager();
        stateManager.SetSection("Azure:Deployments:aks", new JsonObject
        {
            ["Outputs"] = new JsonObject
            {
                ["id"] = new JsonObject
                {
                    ["type"] = "String",
                    ["value"] = $"/subscriptions/{subscriptionId}/resourceGroups/{resourceGroup}/providers/Microsoft.ContainerService/managedClusters/{clusterName}"
                }
            }.ToJsonString()
        });
        var fakeHelm = new FakeHelmRunner();
        var azArguments = new List<string>();

        using var builder = AzureKubernetesTestBuilder.Create(
            output,
            workspace,
            step: "helm-uninstall-aks",
            deploymentStateManager: stateManager,
            helmRunner: fakeHelm);
        var aks = builder.AddAzureKubernetesEnvironment("aks");
        aks.Resource.KubernetesEnvironment.Annotations.Add(
            new HelmReleaseNameAnnotation(ReferenceExpression.Create($"main-release")));
        aks.Resource.KubernetesEnvironment.Annotations.Add(
            new KubernetesNamespaceAnnotation(ReferenceExpression.Create($"main-namespace")));
        aks.Resource.AzCliPathResolverForTesting = () => "/fake/az";
        aks.Resource.AzCommandRunnerForTesting = (_, arguments, _) =>
        {
            azArguments.Add(arguments);
            return Task.FromResult(new AzureKubernetesEnvironmentResource.AzCommandResult(
                0,
                arguments.StartsWith("resource list", StringComparison.Ordinal)
                    ? $"/subscriptions/{subscriptionId}/resourceGroups/{resourceGroup}/providers/Microsoft.ContainerService/managedClusters/{clusterName}"
                    : "apiVersion: v1",
                string.Empty));
        };

        await using var app = builder.Build();
        await app.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(
            [
                $"resource list --resource-group \"{resourceGroup}\" --resource-type Microsoft.ContainerService/managedClusters " +
                $"--name \"{clusterName}\" --query [0].id -o tsv --subscription \"{subscriptionId}\"",
                $"aks get-credentials --resource-group \"{resourceGroup}\" --name \"{clusterName}\" --file - " +
                $"--subscription \"{subscriptionId}\""
            ],
            azArguments);
        var kubeConfigPath = Assert.IsType<string>(aks.Resource.KubernetesEnvironment.KubeConfigPath);
        Assert.Equal(
            $"uninstall main-release --namespace main-namespace --ignore-not-found --kubeconfig \"{kubeConfigPath}\"",
            Assert.Single(
                fakeHelm.Arguments,
                arguments => arguments.StartsWith("uninstall", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task DirectKubernetesCleanupFailsForNeverDeployedAksEnvironment()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var reporter = new TestPipelineActivityReporter(output);
        var stateManager = new InMemoryDeploymentStateManager();
        using var builder = AzureKubernetesTestBuilder.Create(
            output,
            workspace,
            step: "helm-uninstall-same-name-as-ambient-release",
            deploymentStateManager: stateManager,
            activityReporter: reporter);

        var aks = builder.AddAzureKubernetesEnvironment("aks");
        aks.AddHelmChart("same-name-as-ambient-release", "oci://example.com/chart", "1.0.0")
            .WithDestroy();

        await using var app = builder.Build();
        await app.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(CompletionState.CompletedWithError, reporter.ResultCompletionState);
        Assert.Equal(
            "Step 'aks-get-credentials-for-destroy-aks' failed: " +
            "No Azure deployment state was found for AKS environment 'aks'. " +
            "Cluster cleanup cannot run without an isolated kubeconfig.",
            reporter.CompletionMessage);
        Assert.Equal(
            ["aks-get-credentials-for-destroy-aks", "destroy-prereq"],
            reporter.CreatedSteps
                .Where(step => step.Contains("destroy", StringComparison.Ordinal) ||
                    step.StartsWith("helm-uninstall-", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal));
        Assert.Null(aks.Resource.KubernetesEnvironment.KubeConfigPath);
    }

    private static string GetDirectDependencies(List<string> diagnosticLines, string stepName)
    {
        var targetLine = diagnosticLines.IndexOf($"If targeting '{stepName}':");
        Assert.InRange(targetLine, 0, diagnosticLines.Count - 2);
        return diagnosticLines[targetLine + 1];
    }

    [Fact]
    public async Task DeploymentScopeUsesCurrentDeploymentState()
    {
        const string subscriptionId = "00000000-0000-0000-0000-000000000001";
        const string resourceGroup = "deployment-rg";
        var deploymentStateManager = new InMemoryDeploymentStateManager();
        deploymentStateManager.SetSection("Azure", new JsonObject
        {
            ["SubscriptionId"] = subscriptionId,
            ["ResourceGroup"] = resourceGroup
        });

        using var services = new ServiceCollection()
            .AddSingleton<IDeploymentStateManager>(deploymentStateManager)
            .BuildServiceProvider();

        // Nothing is pinned on the resource, so the scope falls back to global deployment state.
        var deploymentScope = await AzureKubernetesEnvironmentResource.ResolveDeploymentScopeAsync(
            scopedSubscription: null,
            scopedResourceGroup: null,
            services,
            TestContext.Current.CancellationToken);

        Assert.Equal(subscriptionId, deploymentScope.SubscriptionId);
        Assert.Equal(resourceGroup, deploymentScope.ResourceGroup);
    }

    [Fact]
    public async Task DeploymentScopeRequiresSubscription()
    {
        var deploymentStateManager = new InMemoryDeploymentStateManager();
        deploymentStateManager.SetSection("Azure", new JsonObject
        {
            ["ResourceGroup"] = "deployment-rg"
        });

        using var services = new ServiceCollection()
            .AddSingleton<IDeploymentStateManager>(deploymentStateManager)
            .BuildServiceProvider();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => AzureKubernetesEnvironmentResource.ResolveDeploymentScopeAsync(
                scopedSubscription: null,
                scopedResourceGroup: null,
                services,
                TestContext.Current.CancellationToken));

        Assert.Equal(
            "Could not resolve the Azure subscription selected for deployment. Ensure Azure provisioning has completed, or set the Azure:SubscriptionId configuration value.",
            exception.Message);
    }

    [Fact]
    public async Task GetResourceGroupUsesDeploymentStateWithoutQueryingAzure()
    {
        var invocations = new List<string>();

        var resourceGroup = await AzureKubernetesEnvironmentResource.GetResourceGroupAsync(
            "/usr/bin/az",
            "deployment-aks",
            "00000000-0000-0000-0000-000000000001",
            "deployment-rg",
            NullLogger.Instance,
            (path, arguments) =>
            {
                invocations.Add(arguments);
                return Task.FromResult(new AzureKubernetesEnvironmentResource.AzCommandResult(0, "unexpected-rg", ""));
            });

        Assert.Equal("deployment-rg", resourceGroup);
        Assert.Empty(invocations);
    }

    [Fact]
    public async Task GetResourceGroupQueryIsScopedToDeploymentSubscription()
    {
        const string subscriptionId = "00000000-0000-0000-0000-000000000001";
        var invocations = new List<string>();

        var resourceGroup = await AzureKubernetesEnvironmentResource.GetResourceGroupAsync(
            "/usr/bin/az",
            "deployment-aks",
            subscriptionId,
            savedResourceGroup: null,
            NullLogger.Instance,
            (path, arguments) =>
            {
                invocations.Add(arguments);
                return Task.FromResult(new AzureKubernetesEnvironmentResource.AzCommandResult(0, "queried-rg\n", ""));
            });

        Assert.Equal("queried-rg", resourceGroup);
        Assert.Equal(
            [$"resource list --resource-type Microsoft.ContainerService/managedClusters --name \"deployment-aks\" --query [].resourceGroup -o tsv --subscription \"{subscriptionId}\""],
            invocations);
    }

    [Fact]
    public async Task GetResourceGroupThrowsWhenClusterNameIsAmbiguous()
    {
        const string subscriptionId = "00000000-0000-0000-0000-000000000001";

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => AzureKubernetesEnvironmentResource.GetResourceGroupAsync(
                "/usr/bin/az",
                "deployment-aks",
                subscriptionId,
                savedResourceGroup: null,
                NullLogger.Instance,
                (path, arguments) => Task.FromResult(
                    new AzureKubernetesEnvironmentResource.AzCommandResult(0, "first-rg\nsecond-rg\n", ""))));

        Assert.Equal(
            $"Found 2 AKS clusters named 'deployment-aks' in subscription '{subscriptionId}' " +
            "(resource groups: first-rg, second-rg). Specify which one to use by calling " +
            "AsExistingInResourceGroup on the resource.",
            exception.Message);
    }

    [Fact]
    public async Task GetResourceGroupThrowsWhenClusterIsNotFound()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => AzureKubernetesEnvironmentResource.GetResourceGroupAsync(
                "/usr/bin/az",
                "deployment-aks",
                "00000000-0000-0000-0000-000000000001",
                savedResourceGroup: null,
                NullLogger.Instance,
                (path, arguments) => Task.FromResult(
                    new AzureKubernetesEnvironmentResource.AzCommandResult(0, "\n", ""))));

        Assert.Equal(
            "Could not resolve resource group for AKS cluster 'deployment-aks'. " +
            "Ensure Azure provisioning has completed.",
            exception.Message);
    }

    [Fact]
    public async Task FetchKubeConfigIsScopedToDeploymentSubscription()
    {
        const string subscriptionId = "00000000-0000-0000-0000-000000000001";
        var invocations = new List<string>();

        var kubeConfig = await AzureKubernetesEnvironmentResource.FetchKubeConfigAsync(
            "/usr/bin/az",
            subscriptionId,
            "deployment-rg",
            "deployment-aks",
            (path, arguments) =>
            {
                invocations.Add(arguments);
                return Task.FromResult(new AzureKubernetesEnvironmentResource.AzCommandResult(0, "kubeconfig-content", ""));
            });

        Assert.Equal("kubeconfig-content", kubeConfig);
        Assert.Equal(
            [$"aks get-credentials --resource-group \"deployment-rg\" --name \"deployment-aks\" --file - --subscription \"{subscriptionId}\""],
            invocations);
    }

    [Fact]
    public async Task FetchKubeConfigThrowsWhenAzureCliFails()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => AzureKubernetesEnvironmentResource.FetchKubeConfigAsync(
                "/usr/bin/az",
                "00000000-0000-0000-0000-000000000001",
                "deployment-rg",
                "deployment-aks",
                (path, arguments) => Task.FromResult(
                    new AzureKubernetesEnvironmentResource.AzCommandResult(1, "", "subscription not found"))));

        Assert.Equal(
            "az aks get-credentials failed (exit code 1): subscription not found",
            exception.Message);
    }

    [Fact]
    public async Task AksResourceExistsThrowsWhenAzureCliQueryFails()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => AzureKubernetesEnvironmentResource.AksResourceExistsAsync(
                "/usr/bin/az",
                "00000000-0000-0000-0000-000000000001",
                "deployment-rg",
                "deployment-aks",
                (path, arguments) => Task.FromResult(
                    new AzureKubernetesEnvironmentResource.AzCommandResult(1, "", "authentication failed"))));

        Assert.Equal(
            "az resource list failed while checking AKS cluster existence (exit code 1): authentication failed",
            exception.Message);
    }

    [Fact]
    public async Task AksResourceDoesNotExistWhenResourceGroupWasDeleted()
    {
        var exists = await AzureKubernetesEnvironmentResource.AksResourceExistsAsync(
            "/usr/bin/az",
            "00000000-0000-0000-0000-000000000001",
            "deleted-rg",
            "deployment-aks",
            (path, arguments) => Task.FromResult(
                new AzureKubernetesEnvironmentResource.AzCommandResult(
                    3,
                    "",
                    "(ResourceGroupNotFound) Resource group 'deleted-rg' could not be found.")));

        Assert.False(exists);
    }

    [Fact]
    public async Task GetCredentialsStepScopesEveryAzureCliCallToDeploymentSubscription()
    {
        const string subscriptionId = "00000000-0000-0000-0000-000000000001";
        const string clusterName = "provisioned-aks";

        using var workspace = TemporaryWorkspace.Create(output);
        var deploymentStateManager = new InMemoryDeploymentStateManager();
        deploymentStateManager.SetSection("Azure", new JsonObject
        {
            ["SubscriptionId"] = subscriptionId
        });
        using var builder = AzureKubernetesTestBuilder.Create(
            output,
            workspace,
            deploymentStateManager: deploymentStateManager);

        var aks = builder.AddAzureKubernetesEnvironment("aks");

        // The cluster ID is authoritative even when deployment state has no resource group.
        aks.Resource.Outputs["id"] = $"/subscriptions/{subscriptionId}/resourceGroups/queried-rg/providers/Microsoft.ContainerService/managedClusters/{clusterName}";

        var invocations = new List<string>();
        aks.Resource.AzCliPathResolverForTesting = () => "/usr/bin/az";
        aks.Resource.AzCommandRunnerForTesting = (path, arguments, logger) =>
        {
            invocations.Add(arguments);

            // The resource-group query runs first and returns the group the cluster lives in;
            // the get-credentials call that follows returns kubeconfig content.
            return Task.FromResult(arguments.StartsWith("resource list", StringComparison.Ordinal)
                ? new AzureKubernetesEnvironmentResource.AzCommandResult(0, "queried-rg\n", "")
                : new AzureKubernetesEnvironmentResource.AzCommandResult(0, "kubeconfig-content", ""));
        };

        await using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        var pipelineContext = new PipelineContext(
            model,
            app.Services.GetRequiredService<DistributedApplicationExecutionContext>(),
            app.Services,
            NullLogger.Instance,
            TestContext.Current.CancellationToken);

        // The resource carries several PipelineStepAnnotations (the base provisioning resource
        // contributes its own), so collect every step and select the one under test by name.
        var steps = new List<PipelineStep>();
        foreach (var annotation in aks.Resource.Annotations.OfType<PipelineStepAnnotation>())
        {
            steps.AddRange(await annotation.CreateStepsAsync(new PipelineStepFactoryContext
            {
                PipelineContext = pipelineContext,
                Resource = aks.Resource
            }));
        }

        var getCredentialsStep = Assert.Single(steps, step => step.Name == "aks-get-credentials-aks");

        // BicepOutputReference.GetValueAsync awaits this source before reading Outputs, so the
        // step would block forever without it. Provisioning normally completes it, and nothing
        // provisions here. It must be signalled after step creation because the base resource's
        // PipelineStepAnnotation assigns a fresh, incomplete source each time steps are built.
        Assert.NotNull(aks.Resource.ProvisioningTaskCompletionSource);
        aks.Resource.ProvisioningTaskCompletionSource.TrySetResult();

        await using var reportingStep = await new NullPublishingActivityReporter().CreateStepAsync("test");
        await getCredentialsStep.Action(new PipelineStepContext
        {
            PipelineContext = pipelineContext,
            ReportingStep = reportingStep
        });

        // Assert on the exact command lines the step issued. This is what makes the test
        // guard the call site: reverting either call to an unscoped invocation fails here.
        Assert.Equal(
            [
                $"aks get-credentials --resource-group \"queried-rg\" --name \"{clusterName}\" --file - --subscription \"{subscriptionId}\""
            ],
            invocations);

        // The copy-paste hint shown to users must carry the subscription too, otherwise it
        // reproduces the original bug by hand on whatever subscription az defaults to.
        var connectHint = Assert.Single(
            pipelineContext.Summary.Items,
            item => item.Key == "🔑 Connect to cluster");
        Assert.Equal(
            $"`az aks get-credentials --resource-group 'queried-rg' --name '{clusterName}' --subscription {subscriptionId}`",
            connectHint.Value);

        Assert.Equal(
            "kubeconfig-content",
            await File.ReadAllTextAsync(aks.Resource.KubernetesEnvironment.KubeConfigPath!, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetCredentialsStepUsesExistingClusterScopeInsteadOfDeploymentState()
    {
        const string appSubscriptionId = "00000000-0000-0000-0000-000000000001";
        const string clusterSubscriptionId = "00000000-0000-0000-0000-000000000002";
        const string clusterResourceGroup = "shared-platform-rg";
        const string clusterName = "shared-aks";

        using var workspace = TemporaryWorkspace.Create(output);
        // The app deploys into its own subscription and resource group...
        var deploymentStateManager = new InMemoryDeploymentStateManager();
        deploymentStateManager.SetSection("Azure", new JsonObject
        {
            ["SubscriptionId"] = appSubscriptionId,
            ["ResourceGroup"] = "app-rg"
        });
        using var builder = AzureKubernetesTestBuilder.Create(
            output,
            workspace,
            deploymentStateManager: deploymentStateManager);

        // ...but the cluster it targets already exists somewhere else entirely.
        var aks = builder.AddAzureKubernetesEnvironment("aks")
            .AsExistingInResourceGroup(clusterName, clusterResourceGroup, clusterSubscriptionId);

        aks.Resource.Outputs["id"] = $"/subscriptions/{clusterSubscriptionId}/resourceGroups/{clusterResourceGroup}/providers/Microsoft.ContainerService/managedClusters/{clusterName}";

        var invocations = new List<string>();
        aks.Resource.AzCliPathResolverForTesting = () => "/usr/bin/az";
        aks.Resource.AzCommandRunnerForTesting = (path, arguments, logger) =>
        {
            invocations.Add(arguments);
            return Task.FromResult(new AzureKubernetesEnvironmentResource.AzCommandResult(0, "kubeconfig-content", ""));
        };

        await using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        var pipelineContext = new PipelineContext(
            model,
            app.Services.GetRequiredService<DistributedApplicationExecutionContext>(),
            app.Services,
            NullLogger.Instance,
            TestContext.Current.CancellationToken);

        var steps = new List<PipelineStep>();
        foreach (var annotation in aks.Resource.Annotations.OfType<PipelineStepAnnotation>())
        {
            steps.AddRange(await annotation.CreateStepsAsync(new PipelineStepFactoryContext
            {
                PipelineContext = pipelineContext,
                Resource = aks.Resource
            }));
        }

        var getCredentialsStep = Assert.Single(steps, step => step.Name == "aks-get-credentials-aks");

        Assert.NotNull(aks.Resource.ProvisioningTaskCompletionSource);
        aks.Resource.ProvisioningTaskCompletionSource.TrySetResult();

        await using var reportingStep = await new NullPublishingActivityReporter().CreateStepAsync("test");
        await getCredentialsStep.Action(new PipelineStepContext
        {
            PipelineContext = pipelineContext,
            ReportingStep = reportingStep
        });

        // Only get-credentials should run: the resource group is pinned by the annotation, so no
        // discovery query is needed. Both scope values must come from the annotation, not the
        // app's own deployment state.
        Assert.Equal(
            [$"aks get-credentials --resource-group \"{clusterResourceGroup}\" --name \"{clusterName}\" --file - --subscription \"{clusterSubscriptionId}\""],
            invocations);

        var connectHint = Assert.Single(
            pipelineContext.Summary.Items,
            item => item.Key == "🔑 Connect to cluster");
        Assert.Equal(
            $"`az aks get-credentials --resource-group '{clusterResourceGroup}' --name '{clusterName}' --subscription {clusterSubscriptionId}`",
            connectHint.Value);
    }

    [Fact]
    public async Task DeploymentScopeFallsBackToDeploymentStateWhenResourcePinsNothing()
    {
        using var services = CreateServicesWithAzureState("sub-global", "rg-global");

        var scope = await AzureKubernetesEnvironmentResource.ResolveDeploymentScopeAsync(
            scopedSubscription: null,
            scopedResourceGroup: null,
            services,
            TestContext.Current.CancellationToken);

        Assert.Equal(("sub-global", "rg-global"), scope);
    }

    [Fact]
    public async Task DeploymentScopeKeepsDeploymentResourceGroupWhenResourcePinsSameSubscription()
    {
        using var services = CreateServicesWithAzureState("sub-global", "rg-global");

        var scope = await AzureKubernetesEnvironmentResource.ResolveDeploymentScopeAsync(
            scopedSubscription: "sub-global",
            scopedResourceGroup: null,
            services,
            TestContext.Current.CancellationToken);

        Assert.Equal(("sub-global", "rg-global"), scope);
    }

    [Fact]
    public async Task DeploymentScopeDropsDeploymentResourceGroupWhenResourcePinsAnotherSubscription()
    {
        using var services = CreateServicesWithAzureState("sub-global", "rg-global");

        var scope = await AzureKubernetesEnvironmentResource.ResolveDeploymentScopeAsync(
            scopedSubscription: "sub-other",
            scopedResourceGroup: null,
            services,
            TestContext.Current.CancellationToken);

        // "rg-global" names a group inside "sub-global" only. Carrying it across the subscription
        // boundary could miss entirely or hit an unrelated group with the same name, so the step
        // must rediscover it instead.
        Assert.Equal(("sub-other", (string?)null), scope);
    }

    [Fact]
    public async Task DeploymentScopeUsesDeploymentSubscriptionWhenResourcePinsOnlyResourceGroup()
    {
        using var services = CreateServicesWithAzureState("sub-global", "rg-global");

        var scope = await AzureKubernetesEnvironmentResource.ResolveDeploymentScopeAsync(
            scopedSubscription: null,
            scopedResourceGroup: "rg-pinned",
            services,
            TestContext.Current.CancellationToken);

        Assert.Equal(("sub-global", "rg-pinned"), scope);
    }

    [Fact]
    public async Task DeploymentScopeIgnoresDeploymentStateWhenResourcePinsBothValues()
    {
        // No Azure section at all: a fully pinned resource must not depend on deployment state.
        var services = new ServiceCollection()
            .AddSingleton<IDeploymentStateManager>(new InMemoryDeploymentStateManager())
            .BuildServiceProvider();

        var scope = await AzureKubernetesEnvironmentResource.ResolveDeploymentScopeAsync(
            scopedSubscription: "sub-pinned",
            scopedResourceGroup: "rg-pinned",
            services,
            TestContext.Current.CancellationToken);

        Assert.Equal(("sub-pinned", "rg-pinned"), scope);
    }

    [Fact]
    public async Task DeploymentScopeResolvesParameterBackedScopeValues()
    {
        using var services = CreateServicesWithAzureState("sub-global", "rg-global");

        var subscriptionParameter = new ParameterResource("sub", _ => "sub-from-parameter");
        var resourceGroupParameter = new ParameterResource("rg", _ => "rg-from-parameter");

        var scope = await AzureKubernetesEnvironmentResource.ResolveDeploymentScopeAsync(
            subscriptionParameter,
            resourceGroupParameter,
            services,
            TestContext.Current.CancellationToken);

        Assert.Equal(("sub-from-parameter", "rg-from-parameter"), scope);
    }

    [Fact]
    public async Task DeploymentScopeThrowsWhenScopeProviderResolvesNull()
    {
        using var services = CreateServicesWithAzureState("sub-global", "rg-global");

        // Provisioning rejects a null scope value outright. Silently substituting the app's own
        // subscription here would diverge from that and could adopt a same-named cluster elsewhere.
        var unavailableSubscription = new ParameterResource("sub", _ => null!);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => AzureKubernetesEnvironmentResource.ResolveDeploymentScopeAsync(
                unavailableSubscription,
                scopedResourceGroup: null,
                services,
                TestContext.Current.CancellationToken));

        Assert.Equal("The Azure resource scope value cannot be null or empty.", exception.Message);
    }

    [Fact]
    public async Task DeploymentScopeThrowsWhenScopeProviderResolvesEmpty()
    {
        using var services = CreateServicesWithAzureState("sub-global", "rg-global");

        // An empty value is dropped by the string.IsNullOrEmpty checks downstream, silently
        // reintroducing the global-scope fallback, so it has to be rejected just like null.
        var emptyResourceGroup = new ParameterResource("rg", _ => "");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => AzureKubernetesEnvironmentResource.ResolveDeploymentScopeAsync(
                scopedSubscription: null,
                emptyResourceGroup,
                services,
                TestContext.Current.CancellationToken));

        Assert.Equal("The Azure resource scope value cannot be null or empty.", exception.Message);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task GetCredentialsStepUsesClusterReferenceScope(bool crossResourceGroup, bool crossSubscription)
    {
        const string scopeSubscriptionId = "00000000-0000-0000-0000-000000000003";
        const string scopeResourceGroup = "scope-assigned-rg";
        const string clusterSubscriptionId = "00000000-0000-0000-0000-000000000002";
        const string clusterResourceGroup = "annotation-rg";
        const string clusterName = "scoped-aks";

        using var workspace = TemporaryWorkspace.Create(output);
        var deploymentStateManager = new InMemoryDeploymentStateManager();
        deploymentStateManager.SetSection("Azure", new JsonObject
        {
            ["SubscriptionId"] = "00000000-0000-0000-0000-000000000001",
            ["ResourceGroup"] = "app-rg"
        });
        using var builder = AzureKubernetesTestBuilder.Create(
            output,
            workspace,
            deploymentStateManager: deploymentStateManager);

        var aks = builder.AddAzureKubernetesEnvironment("aks");
        if (crossSubscription)
        {
            aks.AsExistingInResourceGroup(clusterName, clusterResourceGroup, clusterSubscriptionId);
        }
        else
        {
            aks.AsExisting(
                builder.AddParameter("cluster-name", () => clusterName),
                crossResourceGroup ? builder.AddParameter("cluster-rg", () => clusterResourceGroup) : null);
        }

        aks.Resource.Scope = new AzureBicepResourceScope(scopeResourceGroup, scopeSubscriptionId);
        var expectedResourceGroup = crossResourceGroup ? clusterResourceGroup : scopeResourceGroup;
        var expectedSubscriptionId = crossSubscription ? clusterSubscriptionId : scopeSubscriptionId;
        aks.Resource.Outputs["id"] = $"/subscriptions/{expectedSubscriptionId}/resourceGroups/{expectedResourceGroup}/providers/Microsoft.ContainerService/managedClusters/{clusterName}";

        var manifest = await AzureManifestUtils.GetManifestWithBicep(aks.Resource);
        await Verify(manifest.BicepText, "bicep").UseParameters(crossResourceGroup, crossSubscription);

        var invocations = new List<string>();
        aks.Resource.AzCliPathResolverForTesting = () => "/usr/bin/az";
        aks.Resource.AzCommandRunnerForTesting = (path, arguments, logger) =>
        {
            invocations.Add(arguments);
            return Task.FromResult(new AzureKubernetesEnvironmentResource.AzCommandResult(0, "kubeconfig-content", ""));
        };

        await using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        var pipelineContext = new PipelineContext(
            model,
            app.Services.GetRequiredService<DistributedApplicationExecutionContext>(),
            app.Services,
            NullLogger.Instance,
            TestContext.Current.CancellationToken);

        var steps = new List<PipelineStep>();
        foreach (var annotation in aks.Resource.Annotations.OfType<PipelineStepAnnotation>())
        {
            steps.AddRange(await annotation.CreateStepsAsync(new PipelineStepFactoryContext
            {
                PipelineContext = pipelineContext,
                Resource = aks.Resource
            }));
        }

        var getCredentialsStep = Assert.Single(steps, step => step.Name == "aks-get-credentials-aks");

        Assert.NotNull(aks.Resource.ProvisioningTaskCompletionSource);
        aks.Resource.ProvisioningTaskCompletionSource.TrySetResult();

        await using var reportingStep = await new NullPublishingActivityReporter().CreateStepAsync("test");
        await getCredentialsStep.Action(new PipelineStepContext
        {
            PipelineContext = pipelineContext,
            ReportingStep = reportingStep
        });

        Assert.Equal(
            [$"aks get-credentials --resource-group \"{expectedResourceGroup}\" --name \"{clusterName}\" --file - --subscription \"{expectedSubscriptionId}\""],
            invocations);
    }

    [Theory]
    [InlineData("/subscriptions/00000000-0000-0000-0000-000000000001/resourceGroups/app-rg/providers/Microsoft.ContainerService/managedClusters/subscription-scoped-aks", true)]
    [InlineData("", false)]
    [InlineData("invalid", false)]
    [InlineData("/subscriptions/00000000-0000-0000-0000-000000000001/resourceGroups/app-rg/providers/Microsoft.Storage/storageAccounts/not-aks", false)]
    public async Task GetCredentialsStepRequiresValidClusterId(string resourceId, bool valid)
    {
        const string subscriptionId = "00000000-0000-0000-0000-000000000001";
        const string clusterName = "subscription-scoped-aks";

        using var workspace = TemporaryWorkspace.Create(output);
        var deploymentStateManager = new InMemoryDeploymentStateManager();
        deploymentStateManager.SetSection("Azure", new JsonObject
        {
            ["SubscriptionId"] = subscriptionId,
            ["ResourceGroup"] = "app-rg"
        });
        using var builder = AzureKubernetesTestBuilder.Create(
            output,
            workspace,
            deploymentStateManager: deploymentStateManager);

        var aks = builder.AddAzureKubernetesEnvironment("aks");

        // A subscription-scoped module pins no resource group; the cluster ID supplies it.
        aks.Resource.Scope = AzureBicepResourceScope.CreateForSubscription(subscriptionId);
        aks.Resource.Outputs["id"] = resourceId;

        var invocations = new List<string>();
        aks.Resource.AzCliPathResolverForTesting = () => "/usr/bin/az";
        aks.Resource.AzCommandRunnerForTesting = (path, arguments, logger) =>
        {
            invocations.Add(arguments);
            return Task.FromResult(new AzureKubernetesEnvironmentResource.AzCommandResult(0, "kubeconfig-content", ""));
        };

        await using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        var pipelineContext = new PipelineContext(
            model,
            app.Services.GetRequiredService<DistributedApplicationExecutionContext>(),
            app.Services,
            NullLogger.Instance,
            TestContext.Current.CancellationToken);

        var steps = new List<PipelineStep>();
        foreach (var annotation in aks.Resource.Annotations.OfType<PipelineStepAnnotation>())
        {
            steps.AddRange(await annotation.CreateStepsAsync(new PipelineStepFactoryContext
            {
                PipelineContext = pipelineContext,
                Resource = aks.Resource
            }));
        }

        var getCredentialsStep = Assert.Single(steps, step => step.Name == "aks-get-credentials-aks");

        Assert.NotNull(aks.Resource.ProvisioningTaskCompletionSource);
        aks.Resource.ProvisioningTaskCompletionSource.TrySetResult();

        await using var reportingStep = await new NullPublishingActivityReporter().CreateStepAsync("test");
        var stepContext = new PipelineStepContext
        {
            PipelineContext = pipelineContext,
            ReportingStep = reportingStep
        };
        if (!valid)
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => getCredentialsStep.Action(stepContext));
            Assert.Equal("The Azure deployment outputs for AKS environment 'aks' do not contain a valid cluster resource ID.", exception.Message);
            Assert.Empty(invocations);
            return;
        }

        await getCredentialsStep.Action(stepContext);

        Assert.Equal(
            [$"aks get-credentials --resource-group \"app-rg\" --name \"{clusterName}\" --file - --subscription \"{subscriptionId}\""],
            invocations);
    }

    [Fact]
    public async Task DeploymentScopeThrowsWhenScopeValueIsEmptyString()
    {
        using var services = CreateServicesWithAzureState("sub-global", "rg-global");

        // Nothing upstream rejects an empty scope string: AsExistingInResourceGroup and the
        // AzureBicepResourceScope constructors only guard against null. Without this check the
        // value would be treated as unpinned and silently fall back to the global scope.
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => AzureKubernetesEnvironmentResource.ResolveDeploymentScopeAsync(
                scopedSubscription: "",
                scopedResourceGroup: null,
                services,
                TestContext.Current.CancellationToken));

        Assert.Equal("The Azure resource scope value cannot be null or empty.", exception.Message);
    }

    private static ServiceProvider CreateServicesWithAzureState(string subscriptionId, string? resourceGroup)
    {
        var deploymentStateManager = new InMemoryDeploymentStateManager();
        var azureState = new JsonObject { ["SubscriptionId"] = subscriptionId };

        if (resourceGroup is not null)
        {
            azureState["ResourceGroup"] = resourceGroup;
        }

        deploymentStateManager.SetSection("Azure", azureState);

        return new ServiceCollection()
            .AddSingleton<IDeploymentStateManager>(deploymentStateManager)
            .BuildServiceProvider();
    }

}
