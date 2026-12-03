// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREDOTNETTOOL
#pragma warning disable ASPIREEXTENSION001
#pragma warning disable ASPIRECSHARPAPPS001
#pragma warning disable ASPIREPROJECTS001
#pragma warning disable CS0618

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.Configuration;

namespace Aspire.Hosting.Dotnet.Tests;

public class ResourceSubstitutionTests
{
    [Fact]
    public void RunAsToolDoesNotUseProjectDebugLaunch()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);
        var path = Path.Combine(builder.AppHostDirectory, "service", "service.csproj");
        var project = builder.AddProject("project", path, o => o.ExcludeLaunchProfile = true);
        var csharp = builder.AddCSharpApp("csharp", path, o => o.ExcludeLaunchProfile = true);
        var dotnet = builder.AddDotnetProject("dotnet", path, o => o.ExcludeLaunchProfile = true);
        IResource[] resources = [project.Resource, csharp.Resource, dotnet.Resource];

        Assert.All(resources, resource => Assert.Single(resource.Annotations.OfType<SupportsDebuggingAnnotation>()));
        project.RunAsTool();
        csharp.RunAsTool();
        dotnet.RunAsTool();

        foreach (var debugSessionInfo in new string?[]
        {
            null,
            """{"protocols_supported":["2024-03-03"],"supported_launch_configurations":["project"]}"""
        })
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DEBUG_SESSION_PORT"] = "12345",
                ["DEBUG_SESSION_INFO"] = debugSessionInfo
            }).Build();

            Assert.All(resources, resource =>
            {
                Assert.Empty(resource.Annotations.OfType<IProjectMetadata>());
                Assert.Empty(resource.Annotations.OfType<SupportsDebuggingAnnotation>());
                Assert.Single(resource.Annotations.OfType<DotnetToolAnnotation>());
                Assert.False(resource.SupportsDebugging(configuration, out _));
            });
        }
    }

    [Fact]
    public void SubstitutionMaintainsProjectRebuilderAndLaunchDefaults()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);
        // RunAsProject reads launch settings eagerly, so use an existing file without requiring a test workspace.
        var path = typeof(ResourceSubstitutionTests).Assembly.Location;
        var tool = builder.AddProject("tool", path, o => o.ExcludeLaunchProfile = true);
        var container = builder.AddDotnetProject("container", path, o => o.ExcludeLaunchProfile = true);
        var project = builder.AddContainer("project", "placeholder");

        Assert.Single(tool.Resource.Annotations.OfType<ProjectLaunchDefaultsAnnotation>());
        Assert.Single(container.Resource.Annotations.OfType<ProjectLaunchDefaultsAnnotation>());
        Assert.Collection(builder.Resources.OfType<ProjectRebuilderResource>(),
            rebuilder => Assert.Same(tool.Resource, rebuilder.Parent),
            rebuilder => Assert.Same(container.Resource, rebuilder.Parent));

        tool.RunAsTool();
        container.RunAsContainer();
        project.RunAsProject(path);

        Assert.Empty(tool.Resource.Annotations.OfType<ProjectLaunchDefaultsAnnotation>());
        Assert.Empty(container.Resource.Annotations.OfType<ProjectLaunchDefaultsAnnotation>());
        Assert.Single(project.Resource.Annotations.OfType<ProjectLaunchDefaultsAnnotation>());
        var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>());
        Assert.Equal("project-rebuilder", rebuilder.Name);
        Assert.Same(project.Resource, rebuilder.Parent);
        Assert.Equal(path, rebuilder.ProjectPath);
    }

    [Fact]
    public void ContainerImagesAndPublishersAreSharedOnlyForTheSameProjectPath()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);
        var relativePath = Path.Combine("first", "service.csproj");
        var firstPath = Path.GetFullPath(relativePath, builder.AppHostDirectory);
        var secondPath = Path.Combine(builder.AppHostDirectory, "second", "service.csproj");

        var first = builder.AddContainer("first", "placeholder").WaitForSharedContainerImage(firstPath);
        var same = builder.AddContainer("same", "placeholder").WaitForSharedContainerImage(relativePath);
        var second = builder.AddContainer("second", "placeholder").WaitForSharedContainerImage(secondPath);
        var project = builder.AddDotnetProject("project", firstPath, o => o.ExcludeLaunchProfile = true).RunAsContainer();

        var firstImage = Assert.Single(first.Resource.Annotations.OfType<ContainerImageAnnotation>());
        var sameImage = Assert.Single(same.Resource.Annotations.OfType<ContainerImageAnnotation>());
        var secondImage = Assert.Single(second.Resource.Annotations.OfType<ContainerImageAnnotation>());
        var projectImage = Assert.Single(project.Resource.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal(firstImage.Image, sameImage.Image);
        Assert.Equal(firstImage.Image, projectImage.Image);
        Assert.NotEqual(firstImage.Image, secondImage.Image);

        var firstWait = Assert.Single(first.Resource.Annotations.OfType<WaitAnnotation>());
        var sameWait = Assert.Single(same.Resource.Annotations.OfType<WaitAnnotation>());
        var secondWait = Assert.Single(second.Resource.Annotations.OfType<WaitAnnotation>());
        var projectWait = Assert.Single(project.Resource.Annotations.OfType<WaitAnnotation>(),
            wait => ReferenceEquals(firstWait.Resource, wait.Resource));
        Assert.All(new[] { firstWait, sameWait, secondWait, projectWait },
            wait => Assert.Equal(WaitType.WaitForCompletion, wait.WaitType));
        Assert.Same(firstWait.Resource, sameWait.Resource);
        Assert.Same(firstWait.Resource, projectWait.Resource);
        Assert.NotSame(firstWait.Resource, secondWait.Resource);
        Assert.NotEqual(firstWait.Resource.Name, secondWait.Resource.Name);
    }
}
