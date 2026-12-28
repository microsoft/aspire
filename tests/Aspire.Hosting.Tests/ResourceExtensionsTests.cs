// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREPIPELINES003 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.

using Aspire.Dashboard.Model;
using Aspire.Hosting.Ats;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.Tests;

[Trait("Partition", "2")]
public class ResourceExtensionsTests
{
    [Theory]
    [InlineData("worker", "worker", null)]
    [InlineData("worker:v1", "worker", "v1")]
    [InlineData("team/worker:v1", "team/worker", "v1")]
    [InlineData("localhost:5000/team/worker", "localhost:5000/team/worker", null)]
    [InlineData("localhost:5000/team/worker:v1", "localhost:5000/team/worker", "v1")]
    [InlineData("worker@sha256:abc", "worker@sha256:abc", null)]
    public void SplitContainerImageNameAndTagSeparatesOnlyTheTag(string imageReference, string expectedName, string? expectedTag)
    {
        var (imageName, imageTag) = ResourceExtensions.SplitContainerImageNameAndTag(imageReference);

        Assert.Equal(expectedName, imageName);
        Assert.Equal(expectedTag, imageTag);
    }

    [Fact]
    public void GetResourceTypeReturnsProjectForExecutableResourceWithProjectMetadata()
    {
        // An annotation-based project (e.g. DotnetProjectResource) derives from ExecutableResource but
        // carries IProjectMetadata, so it must be classified as a project. This is what seeds the initial
        // CustomResourceSnapshot.ResourceType with "Project" instead of "Executable".
        var resource = new ExecutableResource("proj", "dotnet", "/app");
        resource.Annotations.Add(new TestProjectMetadata());

        Assert.Equal(KnownResourceTypes.Project, resource.GetResourceType());
    }

    [Fact]
    public void GetResourceTypeReturnsExecutableForExecutableResourceWithoutProjectMetadata()
    {
        var resource = new ExecutableResource("exe", "dotnet", "/app");

        Assert.Equal(KnownResourceTypes.Executable, resource.GetResourceType());
    }

#pragma warning disable ASPIRETOOLRESOURCE001, CS0618 // Verify integration-authoring classification and legacy project precedence.
    [Fact]
    public void ToolMarkerClassifiesExecutablesWithoutOverridingOtherResourceKinds()
    {
        var executable = new MarkedExecutableResource("tool");
        executable.Annotations.Add(new TestProjectMetadata());

        Assert.Equal(KnownResourceTypes.Tool, executable.GetResourceType());
        Assert.Equal(KnownResourceTypes.Tool, executable.ResourceTypeDisplayName);
        Assert.Equal(KnownResourceTypes.Project, new MarkedProjectResource("project").GetResourceType());
        Assert.Equal(KnownResourceTypes.Container, new MarkedContainerResource("container").GetResourceType());
        Assert.Equal(nameof(MarkedResource), new MarkedResource("custom").GetResourceType());
    }
#pragma warning restore ASPIRETOOLRESOURCE001, CS0618

    [Fact]
    public void TryGetAnnotationsOfTypeReturnsFalseWhenNoAnnotations()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var parent = builder.AddResource(new ParentResource("parent"));

        Assert.False(parent.Resource.HasAnnotationOfType<DummyAnnotation>());
        Assert.False(parent.Resource.TryGetAnnotationsOfType<DummyAnnotation>(out var annotations));
        Assert.Null(annotations);
    }

    [Fact]
    public void TryGetAnnotationsOfTypeReturnsFalseWhenOnlyAnnotationsOfOtherTypes()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var parent = builder.AddResource(new ParentResource("parent"))
                            .WithAnnotation(new AnotherDummyAnnotation());

        Assert.False(parent.Resource.HasAnnotationOfType<DummyAnnotation>());
        Assert.False(parent.Resource.TryGetAnnotationsOfType<DummyAnnotation>(out var annotations));
        Assert.Null(annotations);
    }

    [Fact]
    public void TryGetAnnotationsOfTypeReturnsTrueWhenNoAnnotations()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var parent = builder.AddResource(new ParentResource("parent"))
                            .WithAnnotation(new DummyAnnotation());

        Assert.True(parent.Resource.HasAnnotationOfType<DummyAnnotation>());
        Assert.True(parent.Resource.TryGetAnnotationsOfType<DummyAnnotation>(out var annotations));
        Assert.Single(annotations);
    }

    [Fact]
    public async Task DeferredEnvironmentCallbacksRunAfterOrdinaryCallbacksInRegistrationOrder()
    {
        var resource = new ContainerResource("test");
        var calls = new List<string>();
        var first = new EnvironmentCallbackAnnotation((EnvironmentCallbackContext _) => calls.Add("first"));
        var deferredFirst = new EnvironmentCallbackAnnotation((EnvironmentCallbackContext _) => calls.Add("deferred-first"))
        {
            ExecuteAfterOtherCallbacks = true
        };
        var second = new EnvironmentCallbackAnnotation((EnvironmentCallbackContext _) => calls.Add("second"));
        var deferredSecond = new EnvironmentCallbackAnnotation((EnvironmentCallbackContext _) => calls.Add("deferred-second"))
        {
            ExecuteAfterOtherCallbacks = true
        };
        resource.Annotations.Add(first);
        resource.Annotations.Add(deferredFirst);
        resource.Annotations.Add(second);
        resource.Annotations.Add(deferredSecond);

        Assert.True(resource.TryGetAnnotationsOfType<EnvironmentCallbackAnnotation>(out var annotations));
        Assert.Collection(annotations,
            annotation => Assert.Same(first, annotation),
            annotation => Assert.Same(second, annotation),
            annotation => Assert.Same(deferredFirst, annotation),
            annotation => Assert.Same(deferredSecond, annotation));

        await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(resource);
        await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(resource);

        Assert.Equal(["first", "second", "deferred-first", "deferred-second"], calls);
    }

    [Fact]
    public void TryGetAnnotationsIncludingAncestorsOfTypeReturnsAnnotationFromParentDirectly()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var parent = builder.AddResource(new ParentResource("parent"))
                            .WithAnnotation(new DummyAnnotation());

        Assert.True(parent.Resource.HasAnnotationIncludingAncestorsOfType<DummyAnnotation>());
        Assert.True(parent.Resource.TryGetAnnotationsIncludingAncestorsOfType<DummyAnnotation>(out var annotations));
        Assert.Single(annotations);
    }

    [Fact]
    public void TryGetAnnotationIncludingAncestorsOfTypeReturnsFalseWhenNoAnnotations()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var parent = builder.AddResource(new ParentResource("parent"));

        Assert.False(parent.Resource.HasAnnotationIncludingAncestorsOfType<DummyAnnotation>());
        Assert.False(parent.Resource.TryGetAnnotationsIncludingAncestorsOfType<DummyAnnotation>(out var annotations));
        Assert.Null(annotations);
    }

    [Fact]
    public void TryGetAnnotationIncludingAncestorsOfTypeReturnsFalseWhenOnlyAnnotationsOfOtherTypes()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var parent = builder.AddResource(new ParentResource("parent"))
                            .WithAnnotation(new AnotherDummyAnnotation());

        Assert.False(parent.Resource.HasAnnotationIncludingAncestorsOfType<DummyAnnotation>());
        Assert.False(parent.Resource.TryGetAnnotationsIncludingAncestorsOfType<DummyAnnotation>(out var annotations));
        Assert.Null(annotations);
    }

    [Fact]
    public void TryGetAnnotationIncludingAncestorsOfTypeReturnsFalseWhenOnlyAnnotationsOfOtherTypesIncludingParent()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var parent = builder.AddResource(new ParentResource("parent"))
                            .WithAnnotation(new AnotherDummyAnnotation());

        var child = builder.AddResource(new ChildResource("child", parent.Resource))
                           .WithAnnotation(new AnotherDummyAnnotation());

        Assert.False(parent.Resource.HasAnnotationIncludingAncestorsOfType<DummyAnnotation>());
        Assert.False(child.Resource.TryGetAnnotationsIncludingAncestorsOfType<DummyAnnotation>(out var annotations));
        Assert.Null(annotations);
    }

    [Fact]
    public void TryGetAnnotationsIncludingAncestorsOfTypeReturnsAnnotationFromParent()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var parent = builder.AddResource(new ParentResource("parent"))
                            .WithAnnotation(new DummyAnnotation());

        var child = builder.AddResource(new ChildResource("child", parent.Resource));

        Assert.True(parent.Resource.HasAnnotationIncludingAncestorsOfType<DummyAnnotation>());
        Assert.True(child.Resource.TryGetAnnotationsIncludingAncestorsOfType<DummyAnnotation>(out var annotations));
        Assert.Single(annotations);
    }

    [Fact]
    public void TryGetAnnotationsIncludingAncestorsOfTypeCombinesAnnotationsFromParentAndChild()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var parent = builder.AddResource(new ParentResource("parent"))
                            .WithAnnotation(new DummyAnnotation());

        var child = builder.AddResource(new ChildResource("child", parent.Resource))
                           .WithAnnotation(new DummyAnnotation());

        Assert.True(parent.Resource.HasAnnotationIncludingAncestorsOfType<DummyAnnotation>());
        Assert.True(child.Resource.TryGetAnnotationsIncludingAncestorsOfType<DummyAnnotation>(out var annotations));
        Assert.Equal(2, annotations.Count());
    }

    [Fact]
    public void TryGetAnnotationsIncludingAncestorsOfTypeCombinesAnnotationsFromParentAndChildAndGrandchild()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var parent = builder.AddResource(new ParentResource("parent"))
                            .WithAnnotation(new DummyAnnotation());

        var child = builder.AddResource(new ChildResource("child", parent: parent.Resource))
                           .WithAnnotation(new DummyAnnotation());

        var grandchild = builder.AddResource(new ChildResource("grandchild", parent: child.Resource))
                                .WithAnnotation(new DummyAnnotation());

        Assert.True(parent.Resource.HasAnnotationIncludingAncestorsOfType<DummyAnnotation>());
        Assert.True(grandchild.Resource.TryGetAnnotationsIncludingAncestorsOfType<DummyAnnotation>(out var annotations));
        Assert.Equal(3, annotations.Count());
    }

    [Fact]
    public void GetDeploymentTargetAnnotation_ReturnsNullForDifferentTargetComputeEnvironment()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var requestedEnvironment = builder.AddResource(new ComputeEnvironmentResource("env1"));
        var annotationEnvironment = builder.AddResource(new ComputeEnvironmentResource("env2"));
        var deploymentTarget = builder.AddResource(new ParentResource("target"));

        var resource = builder.AddResource(new ParentResource("resource"))
            .WithAnnotation(new DeploymentTargetAnnotation(deploymentTarget.Resource)
            {
                ComputeEnvironment = annotationEnvironment.Resource
            });

        var annotation = resource.Resource.GetDeploymentTargetAnnotation(requestedEnvironment.Resource);

        Assert.Null(annotation);
    }

    [Fact]
    public void TryGetContainerImageNameReturnsCorrectFormatWhenShaSupplied()
    {
        var builder = DistributedApplication.CreateBuilder();
        var container = builder.AddContainer("grafana", "grafana/grafana", "latest").WithImageSHA256("1adbcc2df3866ff5ec1d836e9d2220c904c7f98901b918d3cc5e1118ab1af991");

        Assert.True(container.Resource.TryGetContainerImageName(out var imageName));
        Assert.Equal("grafana/grafana@sha256:1adbcc2df3866ff5ec1d836e9d2220c904c7f98901b918d3cc5e1118ab1af991", imageName);
    }

    [Fact]
    public void TryGetContainerImageNameReturnsCorrectFormatWhenShaNotSupplied()
    {
        var builder = DistributedApplication.CreateBuilder();
        var container = builder.AddContainer("grafana", "grafana/grafana", "10.3.1");

        Assert.True(container.Resource.TryGetContainerImageName(out var imageName));
        Assert.Equal("grafana/grafana:10.3.1", imageName);
    }

    [Fact]
    public async Task GetEnvironmentVariableValuesAsyncReturnCorrectVariablesInRunMode()
    {
        var builder = DistributedApplication.CreateBuilder();
        var container = builder.AddContainer("elasticsearch", "library/elasticsearch", "8.14.0")
         .WithEnvironment("discovery.type", "single-node")
         .WithEnvironment("xpack.security.enabled", "true")
         .WithEnvironment(context =>
         {
             Assert.NotNull(context.Resource);

             context.EnvironmentVariables["ELASTIC_PASSWORD"] = "p@ssw0rd1";
         });

#pragma warning disable CS0618 // Type or member is obsolete
        var env = await container.Resource.GetEnvironmentVariableValuesAsync().DefaultTimeout();
#pragma warning restore CS0618 // Type or member is obsolete

        Assert.Collection(env,
            env =>
            {
                Assert.Equal("discovery.type", env.Key);
                Assert.Equal("single-node", env.Value);
            },
            env =>
            {
                Assert.Equal("xpack.security.enabled", env.Key);
                Assert.Equal("true", env.Value);
            },
            env =>
            {
                Assert.Equal("ELASTIC_PASSWORD", env.Key);
                Assert.Equal("p@ssw0rd1", env.Value);
            });
    }

    [Fact]
    public async Task GetEnvironmentVariableValuesAsyncReturnCorrectVariablesUsingValueProviderInRunMode()
    {
        var builder = DistributedApplication.CreateBuilder();
        builder.Configuration["Parameters:ElasticPassword"] = "p@ssw0rd1";

        var passwordParameter = builder.AddParameter("ElasticPassword");

        var container = builder.AddContainer("elasticsearch", "library/elasticsearch", "8.14.0")
         .WithEnvironment("discovery.type", "single-node")
         .WithEnvironment("xpack.security.enabled", "true")
         .WithEnvironment("ELASTIC_PASSWORD", passwordParameter);

#pragma warning disable CS0618 // Type or member is obsolete
        var env = await container.Resource.GetEnvironmentVariableValuesAsync().DefaultTimeout();
#pragma warning restore CS0618 // Type or member is obsolete

        Assert.Collection(env,
            env =>
            {
                Assert.Equal("discovery.type", env.Key);
                Assert.Equal("single-node", env.Value);
            },
            env =>
            {
                Assert.Equal("xpack.security.enabled", env.Key);
                Assert.Equal("true", env.Value);
            },
            env =>
            {
                Assert.Equal("ELASTIC_PASSWORD", env.Key);
                Assert.Equal("p@ssw0rd1", env.Value);
            });
    }

    [Fact]
    public async Task GetEnvironmentVariableValuesAsyncReturnCorrectVariablesUsingManifestExpressionProviderInPublishMode()
    {
        var builder = DistributedApplication.CreateBuilder();
        builder.Configuration["Parameters:ElasticPassword"] = "p@ssw0rd1";

        var passwordParameter = builder.AddParameter("ElasticPassword");

        var container = builder.AddContainer("elasticsearch", "library/elasticsearch", "8.14.0")
         .WithEnvironment("discovery.type", "single-node")
         .WithEnvironment("xpack.security.enabled", "true")
         .WithEnvironment("ELASTIC_PASSWORD", passwordParameter);

#pragma warning disable CS0618 // Type or member is obsolete
        var env = await container.Resource.GetEnvironmentVariableValuesAsync(DistributedApplicationOperation.Publish).DefaultTimeout();
#pragma warning restore CS0618 // Type or member is obsolete

        Assert.Collection(env,
            env =>
            {
                Assert.Equal("discovery.type", env.Key);
                Assert.Equal("single-node", env.Value);
            },
            env =>
            {
                Assert.Equal("xpack.security.enabled", env.Key);
                Assert.Equal("true", env.Value);
            },
            env =>
            {
                Assert.Equal("{ElasticPassword.value}", env.Value);
                Assert.False(string.IsNullOrEmpty(env.Value));
            });
    }

    [Fact]
    public async Task GetArgumentValuesAsync_ReturnsCorrectValuesForSpecialCases()
    {
#pragma warning disable CS0618 // Type or member is obsolete
        var builder = DistributedApplication.CreateBuilder();
        var surrogate = builder.AddResource(new ConnectionStringParameterResource("ResourceWithConnectionStringSurrogate", _ => "ConnectionString", null));
        var secretParameter = builder.AddResource(new ParameterResource("SecretParameter", _ => "SecretParameter", true));
        var nonSecretParameter = builder.AddResource(new ParameterResource("NonSecretParameter", _ => "NonSecretParameter"));

        var containerArgs = await builder.AddContainer("elasticsearch", "library/elasticsearch", "8.14.0")
            .WithArgs(surrogate)
            .WithArgs(secretParameter)
            .WithArgs(nonSecretParameter)
            .Resource.GetArgumentValuesAsync().DefaultTimeout();

        Assert.Equal<IEnumerable<string>>(["ConnectionString", "SecretParameter", "NonSecretParameter"], containerArgs);

        // Executables can also have arguments passed in AddExecutable
        var executableArgs = await builder.AddExecutable(
                "ping",
                "ping",
                string.Empty,
                surrogate,
                secretParameter,
                nonSecretParameter)
            .Resource.GetArgumentValuesAsync().DefaultTimeout();

        Assert.Equal<IEnumerable<string>>(["ConnectionString", "SecretParameter", "NonSecretParameter"], executableArgs);
#pragma warning restore CS0618 // Type or member is obsolete
    }

    [Fact]
    public async Task WithImagePushOptions_AddsImagePushOptionsCallbackAnnotation()
    {
        using var builder = TestDistributedApplicationBuilder.Create();

        var containerResource = builder.AddContainer("test-container", "nginx")
            .WithImagePushOptions(context =>
            {
                context.Options.RemoteImageName = "myrepo/myimage";
                context.Options.RemoteImageTag = "test-tag";
            });

        var annotation = Assert.Single(containerResource.Resource.Annotations.OfType<ContainerImagePushOptionsCallbackAnnotation>());

        var options = new ContainerImagePushOptions
        {
            RemoteImageName = "",
            RemoteImageTag = ""
        };
        var context = new ContainerImagePushOptionsCallbackContext
        {
            Resource = containerResource.Resource,
            CancellationToken = CancellationToken.None,
            Options = options
        };
        await annotation.Callback(context);
        Assert.Equal("myrepo/myimage", context.Options.RemoteImageName);
        Assert.Equal("test-tag", context.Options.RemoteImageTag);
    }

    [Fact]
    public void WithImagePushOptions_WithNullBuilder_ThrowsArgumentNullException()
    {
        IResourceBuilder<ContainerResource> builder = null!;

        var ex = Assert.Throws<ArgumentNullException>(() => builder.WithImagePushOptions(context => { }));
        Assert.Equal("builder", ex.ParamName);
    }

    [Fact]
    public void WithImagePushOptions_WithNullCallback_ThrowsArgumentNullException()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var containerResource = builder.AddContainer("test-container", "nginx");

        var ex = Assert.Throws<ArgumentNullException>(() =>
            containerResource.WithImagePushOptions((Action<ContainerImagePushOptionsCallbackContext>)null!));
        Assert.Equal("callback", ex.ParamName);
    }

    [Fact]
    public async Task WithImagePushOptions_CanBeCalledMultipleTimes()
    {
        using var builder = TestDistributedApplicationBuilder.Create();

        var containerResource = builder.AddContainer("test-container", "nginx")
            .WithImagePushOptions(context => context.Options.RemoteImageTag = "tag1")
            .WithImagePushOptions(context => context.Options.RemoteImageName = "myrepo/myimage");

        var annotations = containerResource.Resource.Annotations.OfType<ContainerImagePushOptionsCallbackAnnotation>().ToList();
        Assert.Equal(2, annotations.Count);

        var options = new ContainerImagePushOptions
        {
            RemoteImageName = "",
            RemoteImageTag = ""
        };
        var context = new ContainerImagePushOptionsCallbackContext
        {
            Resource = containerResource.Resource,
            CancellationToken = CancellationToken.None,
            Options = options
        };

        await annotations[0].Callback(context);
        Assert.Equal("tag1", context.Options.RemoteImageTag);

        await annotations[1].Callback(context);
        Assert.Equal("myrepo/myimage", context.Options.RemoteImageName);
    }

    [Fact]
    public void WithImagePushOptions_WorksWithDifferentResourceTypes()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        static void callback(ContainerImagePushOptionsCallbackContext context) => context.Options.RemoteImageTag = "test-tag";

        var containerResource = builder.AddContainer("test-container", "nginx")
            .WithImagePushOptions(callback);
        Assert.Single(containerResource.Resource.Annotations.OfType<ContainerImagePushOptionsCallbackAnnotation>());

#pragma warning disable CS0618 // Retain legacy ProjectResource extension binding and metadata behavior.
        var projectResource = builder.AddProject<Projects.ServiceA>("ServiceA")
#pragma warning restore CS0618
            .WithImagePushOptions(callback);
        Assert.Single(projectResource.Resource.Annotations.OfType<ContainerImagePushOptionsCallbackAnnotation>());

        var executableResource = builder.AddExecutable("test-exec", "dotnet", "myapp.dll")
            .WithImagePushOptions(callback);
        Assert.Single(executableResource.Resource.Annotations.OfType<ContainerImagePushOptionsCallbackAnnotation>());
    }

    [Fact]
    public async Task WithImagePushOptions_WithAsyncCallback_AddsCorrectAnnotation()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var callback = async (ContainerImagePushOptionsCallbackContext context) =>
        {
            await Task.Delay(1);
            context.Options.RemoteImageName = $"myrepo/{context.Resource.Name}";
            context.Options.RemoteImageTag = "async-tag";
        };

        var containerResource = builder.AddContainer("test-container", "nginx")
            .WithImagePushOptions(callback);

        var annotation = Assert.Single(containerResource.Resource.Annotations.OfType<ContainerImagePushOptionsCallbackAnnotation>());
        Assert.NotNull(annotation.Callback);

        var options = new ContainerImagePushOptions
        {
            RemoteImageName = "",
            RemoteImageTag = ""
        };
        var context = new ContainerImagePushOptionsCallbackContext
        {
            Resource = containerResource.Resource,
            CancellationToken = CancellationToken.None,
            Options = options
        };
        await annotation.Callback(context);
        Assert.Equal("myrepo/test-container", context.Options.RemoteImageName);
        Assert.Equal("async-tag", context.Options.RemoteImageTag);
    }

    [Fact]
    public void WithRemoteImageName_SetsImageNameViaAnnotation()
    {
        using var builder = TestDistributedApplicationBuilder.Create();

        var containerResource = builder.AddContainer("test-container", "nginx")
            .WithRemoteImageName("myrepo/myimage");

        var annotation = Assert.Single(containerResource.Resource.Annotations.OfType<ContainerImagePushOptionsCallbackAnnotation>());
        Assert.NotNull(annotation);
    }

    [Fact]
    public void WithRemoteImageTag_SetsImageTagViaAnnotation()
    {
        using var builder = TestDistributedApplicationBuilder.Create();

        var containerResource = builder.AddContainer("test-container", "nginx")
            .WithRemoteImageTag("v1.0.0");

        var annotation = Assert.Single(containerResource.Resource.Annotations.OfType<ContainerImagePushOptionsCallbackAnnotation>());
        Assert.NotNull(annotation);
    }

    [Fact]
    public async Task WithContainerFilesSource_Works()
    {
        using var builder = TestDistributedApplicationBuilder.Create();

        var resource = builder.AddResource(new TestContainerFilesResource("test-container"))
            .WithContainerFilesSource("src/path1")
            .WithContainerFilesSource("src/path2");
        Assert.Collection(resource.Resource.Annotations.OfType<ContainerFilesSourceAnnotation>(),
            a => Assert.Equal("src/path1", a.SourcePath),
            a => Assert.Equal("src/path2", a.SourcePath));

        resource
            .ClearContainerFilesSources()
            .WithContainerFilesSource("src/override");

        var annotation = Assert.Single(resource.Resource.Annotations.OfType<ContainerFilesSourceAnnotation>());
        Assert.Equal("src/override", annotation.SourcePath);

        resource.WithContainerFilesSource("src/override2");
        Assert.Collection(resource.Resource.Annotations.OfType<ContainerFilesSourceAnnotation>(),
            a => Assert.Equal("src/override", a.SourcePath),
            a => Assert.Equal("src/override2", a.SourcePath));
    }

    [Fact]
    public void WithContainerFilesExport_AcceptsDecimalFormNumericOptions()
    {
        using var builder = TestDistributedApplicationBuilder.Create();

        var resource = builder.AddContainer("test-container", "nginx")
            .WithContainerFilesExport("/app", ".", new ContainerFilesOptions
            {
                DefaultOwner = 1000.0,
                DefaultGroup = 18.0,
                Umask = 18.0
            });

        var annotation = Assert.Single(resource.Resource.Annotations.OfType<ContainerFileSystemCallbackAnnotation>());
        Assert.Equal(1000, annotation.DefaultOwner);
        Assert.Equal(18, annotation.DefaultGroup);
        Assert.Equal((UnixFileMode)18, annotation.Umask);
    }

    [Theory]
    [InlineData(double.NaN, nameof(ContainerFilesOptions.DefaultOwner))]
    [InlineData(double.PositiveInfinity, nameof(ContainerFilesOptions.DefaultOwner))]
    [InlineData(1000.5, nameof(ContainerFilesOptions.DefaultOwner))]
    [InlineData(-1.0, nameof(ContainerFilesOptions.DefaultOwner))]
    [InlineData(-1.0, nameof(ContainerFilesOptions.DefaultGroup))]
    [InlineData(4096.0, nameof(ContainerFilesOptions.Umask))]
    public void WithContainerFilesExport_RejectsInvalidNumericOptions(double value, string optionName)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var options = optionName switch
        {
            nameof(ContainerFilesOptions.DefaultOwner) => new ContainerFilesOptions { DefaultOwner = value },
            nameof(ContainerFilesOptions.DefaultGroup) => new ContainerFilesOptions { DefaultGroup = value },
            nameof(ContainerFilesOptions.Umask) => new ContainerFilesOptions { Umask = value },
            _ => throw new InvalidOperationException($"Unexpected option '{optionName}'.")
        };

        var exception = Assert.Throws<ArgumentOutOfRangeException>(() =>
            builder.AddContainer("test-container", "nginx").WithContainerFilesExport("/app", ".", options));

        Assert.Equal(optionName, exception.ParamName);
    }

#pragma warning disable ASPIRETOOLRESOURCE001, CS0618 // Exercise tool-marker precedence for independently authored resource kinds.
    private sealed class MarkedExecutableResource(string name) : ExecutableResource(name, "dotnet", "."), IToolResource;

    private sealed class MarkedProjectResource(string name) : ProjectResource(name), IToolResource;

    private sealed class MarkedContainerResource(string name) : ContainerResource(name), IToolResource;

    private sealed class MarkedResource(string name) : Resource(name), IToolResource;
#pragma warning restore ASPIRETOOLRESOURCE001, CS0618

    private sealed class ComputeEnvironmentResource(string name) : Resource(name), IComputeEnvironmentResource
    {
    }

    private sealed class ParentResource(string name) : Resource(name)
    {

    }

    private sealed class ChildResource(string name, Resource parent) : Resource(name), IResourceWithParent<Resource>
    {
        public Resource Parent => parent;
    }

    private sealed class DummyAnnotation : IResourceAnnotation
    {

    }

    private sealed class AnotherDummyAnnotation : IResourceAnnotation
    {

    }

    private sealed class TestProjectMetadata : IProjectMetadata
    {
        public string ProjectPath => "/app/project.csproj";
    }

    private sealed class TestContainerFilesResource(string name) : ContainerResource(name), IResourceWithContainerFiles
    {
    }

    [Theory]
    [InlineData(false)] // No annotation
    [InlineData(true)]  // Empty annotation
    public void TryGetInstances_ReturnsFalse_WhenNoInstances(bool addEmptyAnnotation)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var resource = builder.AddResource(new ParentResource("test"));

        if (addEmptyAnnotation)
        {
            resource.WithAnnotation(new DcpInstancesAnnotation([]));
        }

        var result = resource.Resource.TryGetInstances(out var instances);

        Assert.False(result);
        Assert.Empty(instances);
    }

    [Fact]
    public void TryGetInstances_ReturnsTrue_WhenAnnotationHasInstances()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var resource = builder.AddResource(new ParentResource("test"))
            .WithAnnotation(new DcpInstancesAnnotation([
                new DcpInstance("test-abc123", "abc123", 0),
                new DcpInstance("test-def456", "def456", 1)
            ]));

        var result = resource.Resource.TryGetInstances(out var instances);

        Assert.True(result);
        Assert.Equal(2, instances.Length);
        Assert.Equal("test-abc123", instances[0].Name);
        Assert.Equal("test-def456", instances[1].Name);
    }

    [Theory]
    [InlineData(false)] // No annotation
    [InlineData(true)]  // Empty annotation
    public void GetResolvedResourceNames_ReturnsResourceName_WhenNoInstances(bool addEmptyAnnotation)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var resource = builder.AddResource(new ParentResource("test"));

        if (addEmptyAnnotation)
        {
            resource.WithAnnotation(new DcpInstancesAnnotation([]));
        }

        var result = resource.Resource.GetResolvedResourceNames();

        Assert.Equal(["test"], result);
    }

    [Fact]
    public void GetResolvedResourceNames_ReturnsInstanceNames_WhenAnnotationHasInstances()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var resource = builder.AddResource(new ParentResource("test"))
            .WithAnnotation(new DcpInstancesAnnotation([
                new DcpInstance("test-abc123", "abc123", 0),
                new DcpInstance("test-def456", "def456", 1)
            ]));

        var result = resource.Resource.GetResolvedResourceNames();

        Assert.Equal(["test-abc123", "test-def456"], result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public void ResolveEndpointsTreatsZeroPublicPortAsUnspecified(int? port)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var resource = builder.AddContainer("container", "image")
            .WithEndpoint(name: "tcp", port: port, targetPort: 1234);

        var endpoint = Assert.Single(resource.Resource.ResolveEndpoints());

        Assert.Equal(1234, endpoint.TargetPort.Value);
        Assert.False(endpoint.TargetPort.IsAllocated);
        Assert.False(endpoint.TargetPort.IsImplicit);
        Assert.Equal(1234, endpoint.ExposedPort.Value);
        Assert.False(endpoint.ExposedPort.IsAllocated);
        Assert.True(endpoint.ExposedPort.IsImplicit);
    }
}
