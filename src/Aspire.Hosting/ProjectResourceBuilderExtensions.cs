// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREEXTENSION001
#pragma warning disable ASPIRECERTIFICATES001
#pragma warning disable ASPIREPROJECTS001 // WithProjectDefaults is experimental.
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dashboard;
using Aspire.Hosting.Utils;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>
/// Provides extension methods for <see cref="IDistributedApplicationBuilder"/> to add and configure project resources.
/// </summary>
public static class ProjectResourceBuilderExtensions
{
    /// <summary>
    /// Adds a .NET project to the application model.
    /// </summary>
    /// <typeparam name="TProject">A type that represents the project reference.</typeparam>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource. This name will be used for service discovery when referenced in a dependency.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// This method is obsolete. Use <c>AddDotnetProject</c> from the <c>Aspire.Hosting.Dotnet</c> package instead.
    /// See the <see href="https://github.com/microsoft/aspire/blob/main/docs/migrate-from-addproject.md">migration guide</see>.
    /// </para>
    /// <para>
    /// This overload of the <see cref="AddProject{TProject}(IDistributedApplicationBuilder, string)"/> method takes
    /// a <typeparamref name="TProject"/> type parameter. The <typeparamref name="TProject"/> type parameter is constrained
    /// to types that implement the <see cref="IProjectMetadata"/> interface.
    /// </para>
    /// <para>
    /// Classes that implement the <see cref="IProjectMetadata"/> interface are generated when a .NET project is added as a reference
    /// to the app host project. The generated class contains a property that returns the path to the referenced project file. Using this path
    /// Aspire parses the <c>launchSettings.json</c> file to determine which launch profile to use when running the project, and
    /// what endpoint configuration to automatically generate.
    /// </para>
    /// <para>
    /// The name of the automatically generated project metadata type is a normalized version of the project name. Periods, dashes, and
    /// spaces in project names are converted to underscores. This normalization may lead to naming conflicts. If a conflict occurs the <c>&lt;ProjectReference /&gt;</c>
    /// that references the project can have a <c>AspireProjectMetadataTypeName="..."</c> attribute added to override the name.
    /// </para>
    /// <para name="kestrel">
    /// Note that endpoints coming from the Kestrel configuration are automatically added to the project. The Kestrel Url and Protocols are used
    /// to build the equivalent <see cref="EndpointAnnotation"/>.
    /// </para>
    /// <example>
    /// Legacy example of adding a project to the application model.
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddProject&lt;Projects.InventoryService&gt;("inventoryservice");
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// <remarks>This method is not available in polyglot app hosts. Use the overload with projectPath instead.</remarks>
    /// </remarks>
    [AspireExportIgnore(Reason = "Uses IProjectMetadata generic constraint which is a .NET-specific type.")]
    [Obsolete("Use AddDotnetProject(name, path) from the Aspire.Hosting.Dotnet package instead. There is no generic AddDotnetProject<TProject>; pass the project path instead of the TProject type.")]
    public static IResourceBuilder<ProjectResource> AddProject<TProject>(this IDistributedApplicationBuilder builder, [ResourceName] string name) where TProject : IProjectMetadata, new()
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);

        return builder.AddProject<TProject>(name, _ => { });
    }

    /// <summary>
    /// Adds a .NET project to the application model.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource. This name will be used for service discovery when referenced in a dependency.</param>
    /// <param name="projectPath">The path to the project file.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// This method is obsolete. Use <c>AddDotnetProject</c> from the <c>Aspire.Hosting.Dotnet</c> package instead.
    /// See the <see href="https://github.com/microsoft/aspire/blob/main/docs/migrate-from-addproject.md">migration guide</see>.
    /// </para>
    /// <para>
    /// This overload of the <see cref="AddProject(IDistributedApplicationBuilder, string, string)"/> method adds a project to the application
    /// model using a path to the project file. This allows for projects to be referenced that may not be part of the same solution. If the project
    /// path is not an absolute path then it will be computed relative to the app host directory.
    /// </para>
    /// <inheritdoc cref="AddProject(IDistributedApplicationBuilder, string)" path="/remarks/para[@name='kestrel']" />
    /// <example>
    /// Legacy example of adding a project to the app model via a project path.
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddProject("inventoryservice", @"..\InventoryService\InventoryService.csproj");
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal addProject dispatcher export.")]
    [Obsolete("Use AddDotnetProject(name, path) from the Aspire.Hosting.Dotnet package instead.")]
    public static IResourceBuilder<ProjectResource> AddProject(this IDistributedApplicationBuilder builder, [ResourceName] string name, string projectPath)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(projectPath);

        return builder.AddProject(name, projectPath, _ => { });
    }

    /// <summary>
    /// Adds a .NET project resource
    /// </summary>
    [AspireExport("addProject")]
    [Obsolete("Use addDotnetProject(name, path) from the Aspire.Hosting.Dotnet package instead.")]
    internal static IResourceBuilder<ProjectResource> AddProjectForPolyglot(
        this IDistributedApplicationBuilder builder,
        [ResourceName] string name,
        string projectPath,
        [AspireUnion(typeof(string), typeof(ProjectResourceOptions))] object? launchProfileOrOptions = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(projectPath);

        return launchProfileOrOptions switch
        {
            null => builder.AddProject(name, projectPath),
            string launchProfileName => builder.AddProject(name, projectPath, launchProfileName),
            ProjectResourceOptions options => builder.AddProject(name, projectPath, configure => ApplyProjectResourceOptions(configure, options)),
            _ => throw new ArgumentException("Launch profile must be a string or ProjectResourceOptions.", nameof(launchProfileOrOptions))
        };
    }

    /// <summary>
    /// Adds a .NET project to the application model. By default, this will exist in a Projects namespace. e.g. Projects.MyProject.
    /// If the project is not in a Projects namespace, make sure a project reference is added from the AppHost project to the target project.
    /// </summary>
    /// <typeparam name="TProject">A type that represents the project reference.</typeparam>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource. This name will be used for service discovery when referenced in a dependency.</param>
    /// <param name="launchProfileName">The launch profile to use. If <c>null</c> then no launch profile will be used.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// This method is obsolete. Use <c>AddDotnetProject</c> from the <c>Aspire.Hosting.Dotnet</c> package instead.
    /// See the <see href="https://github.com/microsoft/aspire/blob/main/docs/migrate-from-addproject.md">migration guide</see>.
    /// </para>
    /// <para>
    /// This overload of the <see cref="AddProject{TProject}(IDistributedApplicationBuilder, string)"/> method takes
    /// a <typeparamref name="TProject"/> type parameter. The <typeparamref name="TProject"/> type parameter is constrained
    /// to types that implement the <see cref="IProjectMetadata"/> interface.
    /// </para>
    /// <para>
    /// Classes that implement the <see cref="IProjectMetadata"/> interface are generated when a .NET project is added as a reference
    /// to the app host project. The generated class contains a property that returns the path to the referenced project file. Using this path
    /// Aspire parses the <c>launchSettings.json</c> file to determine which launch profile to use when running the project, and
    /// what endpoint configuration to automatically generate.
    /// </para>
    /// <para>
    /// The name of the automatically generated project metadata type is a normalized version of the project name. Periods, dashes, and
    /// spaces in project names are converted to underscores. This normalization may lead to naming conflicts. If a conflict occurs the <c>&lt;ProjectReference /&gt;</c>
    /// that references the project can have a <c>AspireProjectMetadataTypeName="..."</c> attribute added to override the name.
    /// </para>
    /// <inheritdoc cref="AddProject(IDistributedApplicationBuilder, string)" path="/remarks/para[@name='kestrel']" />
    /// <example>
    /// Legacy example of adding a project to the application model.
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddProject&lt;Projects.InventoryService&gt;("inventoryservice", launchProfileName: "otherLaunchProfile");
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// <remarks>This method is not available in polyglot app hosts. Use the overload with projectPath instead.</remarks>
    /// </remarks>
    [AspireExportIgnore(Reason = "Uses IProjectMetadata generic constraint which is a .NET-specific type.")]
    [Obsolete("Use AddDotnetProject(name, path) from the Aspire.Hosting.Dotnet package instead. There is no generic AddDotnetProject<TProject>; pass the project path instead of the TProject type.")]
    public static IResourceBuilder<ProjectResource> AddProject<TProject>(this IDistributedApplicationBuilder builder, [ResourceName] string name, string? launchProfileName) where TProject : IProjectMetadata, new()
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);

        return builder.AddProject<TProject>(name, options =>
        {
            options.ExcludeLaunchProfile = launchProfileName is null;
            options.LaunchProfileName = launchProfileName;
        });
    }

    /// <summary>
    /// Adds a .NET project to the application model.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource. This name will be used for service discovery when referenced in a dependency.</param>
    /// <param name="projectPath">The path to the project file.</param>
    /// <param name="launchProfileName">The launch profile to use. If <c>null</c> then no launch profile will be used.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// This method is obsolete. Use <c>AddDotnetProject</c> from the <c>Aspire.Hosting.Dotnet</c> package instead.
    /// See the <see href="https://github.com/microsoft/aspire/blob/main/docs/migrate-from-addproject.md">migration guide</see>.
    /// </para>
    /// <para>
    /// This overload of the <see cref="AddProject(IDistributedApplicationBuilder, string, string)"/> method adds a project to the application
    /// model using a path to the project file. This allows for projects to be referenced that may not be part of the same solution. If the project
    /// path is not an absolute path then it will be computed relative to the app host directory.
    /// </para>
    /// <inheritdoc cref="AddProject(IDistributedApplicationBuilder, string)" path="/remarks/para[@name='kestrel']" />
    /// <example>
    /// Legacy example of adding a project to the app model via a project path.
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddProject("inventoryservice", @"..\InventoryService\InventoryService.csproj", launchProfileName: "otherLaunchProfile");
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal addProject dispatcher export.")]
    [Obsolete("Use AddDotnetProject(name, path) from the Aspire.Hosting.Dotnet package instead.")]
    public static IResourceBuilder<ProjectResource> AddProject(this IDistributedApplicationBuilder builder, [ResourceName] string name, string projectPath, string? launchProfileName)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(projectPath);

        return builder.AddProject(name, projectPath, options =>
        {
            options.ExcludeLaunchProfile = launchProfileName is null;
            options.LaunchProfileName = launchProfileName;
        });
    }

    /// <summary>
    /// Adds a .NET project to the application model.
    /// </summary>
    /// <typeparam name="TProject">A type that represents the project reference.</typeparam>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource. This name will be used for service discovery when referenced in a dependency.</param>
    /// <param name="configure">A callback to configure the project resource options.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// This method is obsolete. Use <c>AddDotnetProject</c> from the <c>Aspire.Hosting.Dotnet</c> package instead.
    /// See the <see href="https://github.com/microsoft/aspire/blob/main/docs/migrate-from-addproject.md">migration guide</see>.
    /// </para>
    /// <para>
    /// This overload of the <see cref="AddProject{TProject}(IDistributedApplicationBuilder, string)"/> method takes
    /// a <typeparamref name="TProject"/> type parameter. The <typeparamref name="TProject"/> type parameter is constrained
    /// to types that implement the <see cref="IProjectMetadata"/> interface.
    /// </para>
    /// <para>
    /// Classes that implement the <see cref="IProjectMetadata"/> interface are generated when a .NET project is added as a reference
    /// to the app host project. The generated class contains a property that returns the path to the referenced project file. Using this path
    /// Aspire parses the <c>launchSettings.json</c> file to determine which launch profile to use when running the project, and
    /// what endpoint configuration to automatically generate.
    /// </para>
    /// <para>
    /// The name of the automatically generated project metadata type is a normalized version of the project name. Periods, dashes, and
    /// spaces in project names are converted to underscores. This normalization may lead to naming conflicts. If a conflict occurs the <c>&lt;ProjectReference /&gt;</c>
    /// that references the project can have a <c>AspireProjectMetadataTypeName="..."</c> attribute added to override the name.
    /// </para>
    /// <example>
    /// Legacy example of adding a project to the application model.
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddProject&lt;Projects.InventoryService&gt;("inventoryservice", options => { options.LaunchProfileName = "otherLaunchProfile"; });
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// <remarks>This method is not available in polyglot app hosts. Use the overload with projectPath instead.</remarks>
    /// </remarks>
    [AspireExportIgnore(Reason = "Uses IProjectMetadata generic constraint which is a .NET-specific type.")]
    [Obsolete("Use AddDotnetProject(name, path) from the Aspire.Hosting.Dotnet package instead. There is no generic AddDotnetProject<TProject>; pass the project path instead of the TProject type.")]
    public static IResourceBuilder<ProjectResource> AddProject<TProject>(this IDistributedApplicationBuilder builder, [ResourceName] string name, Action<ProjectResourceOptions> configure) where TProject : IProjectMetadata, new()
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new ProjectResourceOptions();
        configure(options);

        var projectMetadata = new TProject();

        var project = new ProjectResource(name);
        return builder.AddResource(project)
                      .WithAnnotation(projectMetadata)
                      .WithProjectDefaults(options);
    }

    /// <summary>
    /// Adds a .NET project to the application model.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource. This name will be used for service discovery when referenced in a dependency.</param>
    /// <param name="projectPath">The path to the project file or directory.</param>
    /// <param name="configure">A callback to configure the project resource options.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// This method is obsolete. Use <c>AddDotnetProject</c> from the <c>Aspire.Hosting.Dotnet</c> package instead.
    /// See the <see href="https://github.com/microsoft/aspire/blob/main/docs/migrate-from-addproject.md">migration guide</see>.
    /// </para>
    /// <para>
    /// This overload of the <see cref="AddProject(IDistributedApplicationBuilder, string, string)"/> method adds a project to the application
    /// model using a path to the project file or directory. This allows for projects to be referenced that may not be part of the same solution. If the project
    /// path is not an absolute path then it will be computed relative to the app host directory.
    /// </para>
    /// <example>
    /// Legacy example of adding a project to the app model via a project path.
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddProject("inventoryservice", @"..\InventoryService\InventoryService.csproj", options => { options.LaunchProfileName = "otherLaunchProfile"; });
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal addProject dispatcher export.")]
    [Obsolete("Use AddDotnetProject(name, path) from the Aspire.Hosting.Dotnet package instead.")]
    public static IResourceBuilder<ProjectResource> AddProject(this IDistributedApplicationBuilder builder, [ResourceName] string name, string projectPath, Action<ProjectResourceOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(projectPath);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new ProjectResourceOptions();
        configure(options);

        var project = new ProjectResource(name);

        projectPath = PathNormalizer.NormalizePathForCurrentPlatform(Path.Combine(builder.AppHostDirectory, projectPath));

        return builder.AddResource(project)
                      .WithAnnotation(new ProjectMetadata(projectPath))
                      .WithProjectDefaults(options);
    }

    /// <summary>
    /// Adds a C# project or file-based app to the application model.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource. This name will be used for service discovery when referenced in a dependency.</param>
    /// <param name="path">The path to the file-based app file, project file, or project directory.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// This method is obsolete. Use <c>AddDotnetProject</c> from the <c>Aspire.Hosting.Dotnet</c> package instead.
    /// </para>
    /// <para>
    /// This overload of the <see cref="AddCSharpApp(IDistributedApplicationBuilder, string, string)"/> method adds a C# project or file-based app to the application
    /// model using a path to the file-based app .cs file, project file (.csproj), or project directory.
    /// If the path is not an absolute path then it will be computed relative to the app host directory.
    /// </para>
    /// <example>
    /// Add a file-based app to the app model via a file path.
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddCSharpApp("inventoryservice", @"..\InventoryService.cs");
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    [Obsolete("Use AddDotnetProject(name, path) from the Aspire.Hosting.Dotnet package instead.")]
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal addCSharpApp dispatcher export.")]
    public static IResourceBuilder<ProjectResource> AddCSharpApp(this IDistributedApplicationBuilder builder, string name, string path)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(path);

        return builder.AddCSharpApp(name, path, _ => { });
    }

    /// <summary>
    /// Adds a C# application resource
    /// </summary>
    [Obsolete("Use addDotnetProject(name, path) from the Aspire.Hosting.Dotnet package instead.")]
    [AspireExport("addCSharpApp")]
    internal static IResourceBuilder<CSharpAppResource> AddCSharpAppForPolyglot(
        this IDistributedApplicationBuilder builder,
        [ResourceName] string name,
        string path,
        ProjectResourceOptions? options = null)
    {
        return options is null
            ? builder.AddCSharpApp(name, path, _ => { })
            : builder.AddCSharpApp(name, path, configure => ApplyProjectResourceOptions(configure, options));
    }

    /// <summary>
    /// Adds a C# project or file-based app to the application model.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource. This name will be used for service discovery when referenced in a dependency.</param>
    /// <param name="path">The path to the file-based app file, project file, or project directory.</param>
    /// <param name="configure">An optional action to configure the C# app resource options.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// This method is obsolete. Use <c>AddDotnetProject</c> from the <c>Aspire.Hosting.Dotnet</c> package instead.
    /// </para>
    /// <para>
    /// This overload of the <see cref="AddCSharpApp(IDistributedApplicationBuilder, string, string)"/> method adds a C# project or file-based app to the application
    /// model using a path to the file-based app .cs file, project file (.csproj), or project directory.
    /// If the path is not an absolute path then it will be computed relative to the app host directory.
    /// </para>
    /// <example>
    /// Add a file-based app to the app model via a file path.
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddCSharpApp("inventoryservice", @"..\InventoryService.cs", o => o.LaunchProfileName = "https");
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    [Obsolete("Use AddDotnetProject(name, path) from the Aspire.Hosting.Dotnet package instead.")]
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal addCSharpApp dispatcher export.")]
    public static IResourceBuilder<CSharpAppResource> AddCSharpApp(this IDistributedApplicationBuilder builder, [ResourceName] string name, string path, Action<ProjectResourceOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new ProjectResourceOptions();
        configure(options);

        var app = new CSharpAppResource(name);

        path = PathNormalizer.NormalizePathForCurrentPlatform(Path.Combine(builder.AppHostDirectory, path));
        var projectMetadata = new ProjectMetadata(path);

        var resource = builder.AddResource(app)
                              .WithAnnotation(projectMetadata)
                              .WithProjectDefaults(options);

        resource.OnBeforeResourceStarted((r, e, ct) =>
        {
            var projectPath = projectMetadata.ProjectPath;

            // Validate project path
            if (!projectPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) && !projectPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                // Project path did not resolve to a .csproj or .cs file
                var message = Directory.Exists(projectPath)
                    ? $"Path to C# project could not be determined. The directory '{projectPath}' must contain a single .csproj file."
                    : $"The C# app path '{projectPath}' is invalid. The path must be to a .cs file, .csproj file, or directory containing a single .csproj file.";
                throw new DistributedApplicationException(message);
            }

            return Task.CompletedTask;
        });

        return resource;
    }

    private static void ApplyProjectResourceOptions(ProjectResourceOptions target, ProjectResourceOptions source)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(source);

        target.LaunchProfileName = source.LaunchProfileName;
        target.ExcludeLaunchProfile = source.ExcludeLaunchProfile;
        target.ExcludeKestrelEndpoints = source.ExcludeKestrelEndpoints;
    }

    /// <summary>
    /// Applies the standard .NET launch defaults to a resource that is started through the .NET SDK.
    /// </summary>
    /// <typeparam name="TProjectResource">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="options">Options controlling launch profile and Kestrel endpoint handling.</param>
    /// <returns>The resource builder.</returns>
    /// <exception cref="InvalidOperationException">The resource does not carry exactly one <see cref="IProjectMetadata"/> annotation, project metadata changes after defaults are applied, or defaults were already applied.</exception>
    /// <remarks>
    /// <para>
    /// This is the wiring shared by every .NET-launched resource: OpenTelemetry exporter configuration,
    /// launch profile selection and materialization, endpoints derived from launch profile and Kestrel
    /// configuration, <c>ASPNETCORE_URLS</c> / <c>HTTP_PORTS</c> / <c>HTTPS_PORTS</c> and
    /// <c>Kestrel__Endpoints__*__Url</c> environment overrides, and (in run mode) the hidden rebuilder
    /// resource behind the Rebuild command.
    /// </para>
    /// <para>
    /// For TLS-enabled endpoints, an available HTTPS certificate is mapped to Kestrel's default certificate
    /// unless the resource environment already contains <c>Kestrel__Certificates__Default__Path</c>,
    /// <c>Kestrel__Certificates__Default__KeyPath</c>, or <c>Kestrel__Certificates__Default__Subject</c>.
    /// These names are matched case-insensitively. The presence of any of them preserves the existing
    /// certificate configuration, including its password. Settings supplied by earlier HTTPS certificate
    /// callbacks participate in this check.
    /// </para>
    /// <para>
    /// A password alone does not suppress the default PFX configuration. It is replaced by the selected
    /// certificate's password, or removed when that certificate has no password. Certificate settings
    /// loaded separately by the resource application, such as from <c>appsettings.json</c>, are not checked.
    /// </para>
    /// <para>
    /// The resource must carry <see cref="IProjectMetadata"/>. It is intended for language integration
    /// packages that add their own .NET resource type, such as <c>Aspire.Hosting.Dotnet</c>; use
    /// <c>AddDotnetProject</c> from that package for ordinary projects.
    /// </para>
    /// <para>
    /// The project metadata annotation must not be added, removed, or replaced after this method returns.
    /// Aspire validates this before the distributed application starts or publishes.
    /// </para>
    /// </remarks>
    [Experimental("ASPIREPROJECTS001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    [AspireExportIgnore(Reason = "Project launch defaults are applied by the .NET language integration, not by polyglot AppHosts.")]
    public static IResourceBuilder<TProjectResource> WithProjectDefaults<TProjectResource>(this IResourceBuilder<TProjectResource> builder, ProjectResourceOptions options)
        where TProjectResource : class, IResourceWithEnvironment, IResourceWithEndpoints, IResourceWithArgs
    {
        WithProjectDefaultsCore(builder, options, configureWebDefaults: true);

        var launchConfigurationType = ProjectLaunchConfigurationFactory.GetLaunchConfigurationType(
            builder.Resource,
            builder.Resource.GetProjectMetadata());
        return builder.WithDebugSupport(
            mode => ProjectLaunchConfigurationFactory.Create(builder.Resource, mode),
            launchConfigurationType);
    }

    /// <summary>
    /// Applies base .NET project defaults without configuring debugging, ASP.NET endpoints, or web-server settings.
    /// </summary>
    /// <typeparam name="TResource">The resource type.</typeparam>
    /// <param name="builder">The resource builder carrying the project's metadata.</param>
    /// <param name="options">The launch-profile options. Kestrel endpoint options have no effect on base defaults.</param>
    /// <returns>The same resource builder for additional framework-specific configuration.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Project metadata is missing, or project defaults have already been applied.</exception>
    /// <remarks>
    /// <para>
    /// This integration-authoring method configures launch-profile selection and runtime environment, common
    /// telemetry and console logging, project metadata validation, and the Rebuild command's infrastructure.
    /// It does not register IDE debug support, discover Kestrel or launch-profile application URLs, inject
    /// listening-port environment variables, or configure web-server certificates. Framework integrations
    /// explicitly register their own debug support and supply those settings themselves.
    /// </para>
    /// <para>
    /// The caller must attach exactly one <see cref="IProjectMetadata"/> annotation before calling this method
    /// and must not replace it afterward. This method does not create metadata, coordinate initial builds,
    /// select the SDK process invocation, or enable container publishing. Those responsibilities belong to
    /// the language integration's resource factory.
    /// </para>
    /// <para>
    /// Apply either this method or <see cref="WithProjectDefaults{TResource}"/>, once per resource.
    /// The latter includes these base defaults and adds ordinary project debugging and ASP.NET configuration.
    /// </para>
    /// <example>
    /// Configure common defaults before applying an integration's own endpoints and debug support:
    /// <code lang="csharp">
    /// resource.WithDotnetBaseDefaults(new ProjectResourceOptions());
    /// resource.WithHttpEndpoint();
    /// </code>
    /// </example>
    /// </remarks>
    [Experimental("ASPIREPROJECTS001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    [AspireExportIgnore(Reason = "Integration-authoring API that requires .NET project metadata; not an AppHost SDK export.")]
    public static IResourceBuilder<TResource> WithDotnetBaseDefaults<TResource>(
        this IResourceBuilder<TResource> builder,
        ProjectResourceOptions options)
        where TResource : class, IResourceWithEnvironment, IResourceWithEndpoints, IResourceWithArgs
    {
        return WithProjectDefaultsCore(builder, options, configureWebDefaults: false);
    }

    /// <summary>
    /// Determines whether an endpoint is eligible for automatic .NET listening-address environment configuration.
    /// </summary>
    /// <param name="resource">The resource whose endpoint environment filters are applied.</param>
    /// <param name="endpoint">The endpoint to inspect.</param>
    /// <returns>
    /// <see langword="true"/> for an HTTP or HTTPS endpoint without an explicit target-port environment variable
    /// that is accepted by every endpoint environment filter; otherwise, <see langword="false"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="resource"/> or <paramref name="endpoint"/> is null.</exception>
    /// <remarks>
    /// Integration authors use this policy when supplying framework-specific listening-address environment
    /// variables. It does not remove endpoints, change ingress or process arguments, or override explicit
    /// environment values. Callers that suppress automatic configuration must provide an appropriate listening address.
    /// </remarks>
    [Experimental("ASPIREPROJECTS001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    [AspireExportIgnore(Reason = "Integration-authoring endpoint policy; not an AppHost SDK export.")]
    public static bool ShouldInjectEndpointEnvironment(this IResource resource, EndpointReference endpoint)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(endpoint);

        var annotation = endpoint.EndpointAnnotation;
        if (annotation.UriScheme is not ("http" or "https") ||
            annotation.TargetPortEnvironmentVariable is not null)
        {
            return false;
        }

        return resource.Annotations.OfType<EndpointEnvironmentInjectionFilterAnnotation>()
            .All(filter => filter.Filter(annotation));
    }

    private static IResourceBuilder<TProjectResource> WithProjectDefaultsCore<TProjectResource>(
        IResourceBuilder<TProjectResource> builder,
        ProjectResourceOptions options,
        bool configureWebDefaults)
        where TProjectResource : class, IResourceWithEnvironment, IResourceWithEndpoints, IResourceWithArgs
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);

        var projectMetadata = builder.Resource.GetProjectMetadata();

        // Carries the per-endpoint state the wiring below needs, and marks the resource as
        // ".NET-launched" for core features such as the Rebuild command.
        if (!builder.Resource.TryGetLastAnnotation<ProjectLaunchDefaultsAnnotation>(out var launchDefaults))
        {
            launchDefaults = new ProjectLaunchDefaultsAnnotation();
            builder.WithAnnotation(launchDefaults);
        }

        // Applying the defaults twice is rejected rather than ignored because most of the settings and infrastructure
        // added below are not idempotent.
        if (!launchDefaults.TrySetAppliedProjectMetadata(projectMetadata))
        {
            throw new InvalidOperationException(
                $"Project defaults have already been applied to resource '{builder.Resource.Name}'. " +
                $"{nameof(WithProjectDefaults)} and {nameof(WithDotnetBaseDefaults)} both apply project defaults, " +
                "which may only be applied once per resource. A resource factory may apply project defaults automatically. " +
                "Configure the defaults through the resource factory when it exposes project options; otherwise, do not apply them again.");
        }

        launchDefaults.BuildConfiguration = builder.ApplicationBuilder.Configuration["AppHost:BuildConfiguration"];

        // File-based apps (a bare .cs file) are a .NET 10 SDK feature. The check lives here rather than in
        // each Add* method so every .NET-launched resource gets it, and it is deferred to start time because
        // resolving the SDK version shells out to `dotnet --version`.
        builder.OnBeforeResourceStarted(async (r, e, ct) =>
        {
            var currentProjectMetadata = r.GetProjectMetadata();
            if (!currentProjectMetadata.IsFileBasedApp)
            {
                return;
            }

            var projectDirectory = Path.GetDirectoryName(currentProjectMetadata.ProjectPath);
            var versionProvider = e.Services.GetRequiredService<IDotnetSdkVersionProvider>();
            if (await versionProvider.TryGetVersionAsync(projectDirectory, ct).ConfigureAwait(false) is { } version &&
                version.Major < 10)
            {
                throw new DistributedApplicationException($"File-based apps are only supported on .NET 10 or later. The version active in '{projectDirectory}' is {version}.");
            }
        });

        // .NET SDK has experimental support for retries. Enable with env var.
        // https://github.com/open-telemetry/opentelemetry-dotnet/pull/5495
        // Remove once retry feature in opentelemetry-dotnet is enabled by default.
        builder.WithEnvironment(KnownOtelConfigNames.DotnetExperimentalOtlpRetry, "in_memory");

        if (builder.ApplicationBuilder.ExecutionContext.IsRunMode)
        {
            // Starting with .NET 11, the `dotnet` CLI exports its own traces and metrics (service name "dotnet-cli")
            // over OTLP whenever standard OTEL_EXPORTER_OTLP_* variables are present. Project resources are launched
            // with `dotnet run`/`dotnet watch` using the same environment as the app, so the CLI process would
            // report to the dashboard as unrelated "dotnet-cli-<id>" resources with long-running "dotnet run" spans.
            // DOTNET_CLI_TELEMETRY_DISABLE_TRACE_EXPORT only disables the Azure Monitor exporter, not OTLP, so opting
            // out of CLI telemetry is the only switch that stops this without affecting the app's own OTLP export.
            // https://github.com/dotnet/sdk/blob/main/documentation/project-docs/telemetry.md#opentelemetry-otlp-exporter
            // https://github.com/microsoft/aspire/issues/20885
            builder.WithEnvironment(KnownConfigNames.DotnetCliTelemetryOptOut, "true");
        }

        // OTEL settings that are used to improve local development experience.
        if (builder.ApplicationBuilder.ExecutionContext.IsRunMode && builder.ApplicationBuilder.Environment.IsDevelopment())
        {
            // Disable URL query redaction, e.g. ?myvalue=Redacted
            if (configureWebDefaults)
            {
                builder.WithEnvironment(KnownOtelConfigNames.DotnetExperimentalAspNetCoreDisableUrlQueryRedaction, "true");
            }
            builder.WithEnvironment(KnownOtelConfigNames.DotnetExperimentalHttpClientDisableUrlQueryRedaction, "true");
        }

        // The dashboard generates telemetry while processing received telemetry, so automatically exporting
        // that telemetry back to the dashboard would create a loop. Dashboard telemetry export is opt-in.
        if (!string.Equals(builder.Resource.Name, KnownResourceNames.AspireDashboard, StringComparisons.ResourceName))
        {
            builder.WithOtlpExporter();
        }

        builder.ConfigureConsoleLogs();

        if (OperatingSystem.IsWindows())
        {
            // On Windows, the custom certificate trust feature is not supported for .NET projects, so disable it by default.
            builder.WithCertificateTrustScope(CertificateTrustScope.None);
        }

        builder.WithCertificateTrustConfiguration(ctx =>
        {
            if (ctx.Scope != CertificateTrustScope.None && OperatingSystem.IsWindows())
            {
                // Log if the user attempts to enable certificate trust customization on Windows for .NET projects.
                var resourceLogger = ctx.ExecutionContext.Services.GetRequiredService<ResourceLoggerService>();
                var logger = resourceLogger.GetLogger(builder.Resource);
                logger.LogWarning("Certificate trust scope is set to '{Scope}', but the feature is not supported for .NET projects on Windows. No certificate trust customization will be applied. Set the certificate trust scope to 'None' to disable this warning.", Enum.GetName(ctx.Scope));
                return Task.CompletedTask;
            }

            return Task.CompletedTask;
        });

        if (configureWebDefaults)
        {
            builder.WithHttpsCertificateConfiguration(ctx =>
            {
                if (!ctx.Resource.Annotations.OfType<EndpointAnnotation>().Any(e => e.TlsEnabled))
                {
                    return Task.CompletedTask;
                }

                // Preserve an explicit certificate selection as a group. Replacing a PEM Path with a PFX
                // path while retaining KeyPath makes Kestrel load incompatible files.
                // https://github.com/microsoft/aspire/issues/20019
                if (ctx.EnvironmentVariables.Keys.Any(name =>
                    string.Equals(name, KnownAspNetCoreConfigNames.KestrelCertificatesDefaultPath, StringComparisons.EnvironmentVariableName) ||
                    string.Equals(name, KnownAspNetCoreConfigNames.KestrelCertificatesDefaultKeyPath, StringComparisons.EnvironmentVariableName) ||
                    string.Equals(name, KnownAspNetCoreConfigNames.KestrelCertificatesDefaultSubject, StringComparisons.EnvironmentVariableName)))
                {
                    return Task.CompletedTask;
                }

                // Kestrel's default certificate configuration accepts PFX paths directly. This avoids
                // PEM key-pair path handling differences in local development environments.
                ctx.EnvironmentVariables[KnownAspNetCoreConfigNames.KestrelCertificatesDefaultPath] = ctx.PfxPath;
                if (ctx.Password is not null)
                {
                    ctx.EnvironmentVariables[KnownAspNetCoreConfigNames.KestrelCertificatesDefaultPassword] = ctx.Password;
                }
                else
                {
                    ctx.EnvironmentVariables.Remove(KnownAspNetCoreConfigNames.KestrelCertificatesDefaultPassword);
                }

                return Task.CompletedTask;
            });
        }

        var projectResource = builder.Resource;

        // In run mode, create a hidden rebuilder resource for this project.
        if (builder.ApplicationBuilder.ExecutionContext.IsRunMode)
        {
            AddRebuilderResource(builder, projectResource, launchDefaults);
        }

        if (configureWebDefaults && builder.ApplicationBuilder.ExecutionContext.IsPublishMode)
        {
            builder.WithEnvironment(context =>
            {
                // If we have any endpoints & the forwarded headers wasn't disabled then add it
                if (projectResource.GetEndpoints().Any() && !projectResource.Annotations.OfType<DisableForwardedHeadersAnnotation>().Any())
                {
                    context.EnvironmentVariables[KnownAspNetCoreConfigNames.ForwardedHeadersEnabled] = "true";
                }
            });
        }

        if (options.ExcludeLaunchProfile)
        {
            builder.WithAnnotation(new ExcludeLaunchProfileAnnotation());
        }
        else if (!string.IsNullOrEmpty(options.LaunchProfileName))
        {
            builder.WithAnnotation(new LaunchProfileAnnotation(options.LaunchProfileName));
        }
        else
        {
            var appHostDefaultLaunchProfileName = builder.ApplicationBuilder.Configuration["AppHost:DefaultLaunchProfileName"]
                ?? builder.ApplicationBuilder.Configuration["DOTNET_LAUNCH_PROFILE"];
            if (!string.IsNullOrEmpty(appHostDefaultLaunchProfileName))
            {
                builder.WithAnnotation(new DefaultLaunchProfileAnnotation(appHostDefaultLaunchProfileName));
            }
        }

        var effectiveLaunchProfile = options.ExcludeLaunchProfile ? null : projectResource.GetEffectiveLaunchProfile(throwIfNotFound: true);
        var launchProfile = effectiveLaunchProfile?.LaunchProfile;

        void ConfigureLaunchProfileEnvironment()
        {
            if (effectiveLaunchProfile is null)
            {
                return;
            }

            builder.WithEnvironment(context =>
            {
                context.EnvironmentVariables.TryAdd("DOTNET_LAUNCH_PROFILE", effectiveLaunchProfile.Name);
                foreach (var envVar in effectiveLaunchProfile.LaunchProfile.EnvironmentVariables)
                {
                    context.EnvironmentVariables.TryAdd(envVar.Key, Environment.ExpandEnvironmentVariables(envVar.Value));
                }
            });
        }

        if (!configureWebDefaults)
        {
            if (builder.ApplicationBuilder.ExecutionContext.IsRunMode)
            {
                ConfigureLaunchProfileEnvironment();
            }

            return builder;
        }

        // Get all the endpoints from the Kestrel configuration
        var config = GetConfiguration(projectResource);
        var kestrelEndpoints = options.ExcludeKestrelEndpoints ? [] : config.GetSection("Kestrel:Endpoints").GetChildren();

        // Get all the Kestrel configuration endpoint bindings, grouped by scheme
        var kestrelEndpointsByScheme = kestrelEndpoints
            .Where(endpoint => endpoint["Url"] is string)
            .Select(endpoint => new
            {
                EndpointName = endpoint.Key,
                BindingAddress = BindingAddress.Parse(endpoint["Url"]!),
                Protocols = endpoint["Protocols"]
            })
            .GroupBy(entry => entry.BindingAddress.Scheme);

        // Helper to change the transport to http2 if needed
        var isHttp2ConfiguredInKestrelEndpointDefaults = config["Kestrel:EndpointDefaults:Protocols"] == nameof(HttpProtocols.Http2);
        var adjustTransport = (EndpointAnnotation e, string? bindingLevelProtocols = null) =>
        {
            if (bindingLevelProtocols != null)
            {
                // If the Kestrel endpoint has an explicit protocol, use that and ignore any EndpointDefaults
                e.Transport = bindingLevelProtocols == nameof(HttpProtocols.Http2) ? "http2" : e.Transport;
            }
            else if (isHttp2ConfiguredInKestrelEndpointDefaults)
            {
                // Fall back to honoring Http2 specified at EndpointDefaults level
                e.Transport = "http2";
            }
        };

        foreach (var schemeGroup in kestrelEndpointsByScheme)
        {
            // If there is only one endpoint for a given scheme, we use the scheme as the endpoint name
            // Otherwise, we use the actual endpoint names from the config
            var schemeAsEndpointName = schemeGroup.Count() <= 1 ? schemeGroup.Key : null;

            foreach (var endpoint in schemeGroup)
            {
                builder.WithEndpoint(schemeAsEndpointName ?? endpoint.EndpointName, e =>
                {
                    if (builder.ApplicationBuilder.ExecutionContext.IsPublishMode)
                    {
                        // In Publish mode, we could not set the Port because it needs to be the standard
                        // port in scenarios like ACA. So we set the target instead, since we can control that
                        e.TargetPort = endpoint.BindingAddress.Port;
                    }
                    else
                    {
                        // Locally, there is no issue with setting the Port. And in fact, we could not set the
                        // target port because that would break replica sets
                        e.Port = endpoint.BindingAddress.Port;
                    }
                    e.UriScheme = endpoint.BindingAddress.Scheme;

                    e.TargetHost = ParseKestrelHost(endpoint.BindingAddress.Host);

                    adjustTransport(e, endpoint.Protocols);
                    // Keep track of the host separately since EndpointAnnotation doesn't have a host property
                    launchDefaults.KestrelEndpointAnnotationHosts[e] = e.TargetHost;
                },
                createIfNotExists: true);
            }
        }

        // Use environment variables to override endpoints if there is a Kestrel config
        builder.SetKestrelUrlOverrideEnvVariables(launchDefaults);

        if (builder.ApplicationBuilder.ExecutionContext.IsRunMode)
        {
            // We don't need to set ASPNETCORE_URLS if we have Kestrel endpoints configured
            // as Kestrel will get everything it needs from the config.
            if (!kestrelEndpointsByScheme.Any())
            {
                builder.SetAspNetCoreUrls();
            }

            // Process the launch profile and turn it into environment variables and endpoints.
            if (launchProfile is null)
            {
                return builder;
            }

            // If we had found any Kestrel endpoints, we ignore the launch profile endpoints,
            // to match the Kestrel runtime behavior.
            if (!kestrelEndpointsByScheme.Any())
            {
                var urlsFromApplicationUrl = launchProfile.ApplicationUrl?.Split(';', StringSplitOptions.RemoveEmptyEntries) ?? [];
                Dictionary<string, int> endpointCountByScheme = [];
                foreach (var url in urlsFromApplicationUrl)
                {
                    var bindingAddress = BindingAddress.Parse(url);

                    // Keep track of how many endpoints we have for each scheme
                    endpointCountByScheme.TryGetValue(bindingAddress.Scheme, out var count);
                    endpointCountByScheme[bindingAddress.Scheme] = count + 1;

                    // If we have multiple for the same scheme, we differentiate them by appending a number.
                    // We only do this starting with the second endpoint, so that the first stays just http/https.
                    // This allows us to keep the same behavior as "dotnet run".
                    // Also, note that we only do this in Run mode, as in Publish mode those extra endpoints
                    // with generic names would not be easily usable.
                    var endpointName = bindingAddress.Scheme;
                    if (endpointCountByScheme[bindingAddress.Scheme] > 1)
                    {
                        endpointName += endpointCountByScheme[bindingAddress.Scheme];
                    }

                    builder.WithEndpoint(endpointName, e =>
                    {
                        e.Port = bindingAddress.Port;
                        e.TargetHost = ParseKestrelHost(bindingAddress.Host);
                        e.UriScheme = bindingAddress.Scheme;
                        e.FromLaunchProfile = true;
                        adjustTransport(e);
                    },
                    createIfNotExists: true);
                }

                // Update URLs for endpoints from the launch profile if a launchUrl is set
                if (Uri.TryCreate(launchProfile.LaunchUrl, UriKind.RelativeOrAbsolute, out var launchUri))
                {
                    builder.WithUrls(context =>
                    {
                        if (context.Resource.TryGetEndpoints(out var endpoints))
                        {
                            foreach (var endpoint in endpoints)
                            {
                                if (endpoint.FromLaunchProfile)
                                {
                                    var url = context.Urls.FirstOrDefault(u => string.Equals(u.Endpoint?.EndpointName, endpoint.Name, StringComparisons.EndpointAnnotationName));
                                    if (url is not null)
                                    {
                                        if (launchUri.IsAbsoluteUri)
                                        {
                                            // Launch URL is absolute, replace the url entirely
                                            url.Url = launchProfile.LaunchUrl;
                                        }
                                        else
                                        {
                                            // Launch URL is relative so update the URL to use the launchUrl as path/query
                                            var baseUri = new Uri(url.Url);
                                            url.Url = (new Uri(baseUri, launchUri)).ToString();
                                        }
                                    }
                                }
                            }
                        }
                    });
                }
            }

            ConfigureLaunchProfileEnvironment();

            // NOTE: the launch profile command line arguments will be processed by ApplicationExecutor.PrepareProjectExecutables() (either by the IDE or manually passed to run)
        }
        else
        {
            // Set HTTP_PORTS/HTTPS_PORTS in publish mode, to override the default port set in the base image. Note that:
            // - We don't set them if we have Kestrel endpoints configured, as Kestrel will get everything from its config.
            // - We only do that for endpoint set explicitly (.WithHttpEndpoint), not for the ones coming from launch profile.
            //   This is because launch profile endpoints are not meant to be used in production.
            if (!kestrelEndpointsByScheme.Any())
            {
                builder.SetBothPortsEnvVariables(launchDefaults);
            }

            // If we aren't a web project (looking at both launch profile and Kestrel config) we don't automatically add bindings.
            if (launchProfile?.ApplicationUrl == null && !kestrelEndpointsByScheme.Any())
            {
                return builder;
            }

            EndpointAnnotation GetOrCreateEndpointForScheme(string scheme)
            {
                EndpointAnnotation? GetEndpoint(string scheme) =>
                    projectResource.Annotations.OfType<EndpointAnnotation>().FirstOrDefault(sb => sb.UriScheme == scheme || string.Equals(sb.Name, scheme, StringComparisons.EndpointAnnotationName));

                var endpoint = GetEndpoint(scheme);

                // If there is no endpoint named after the scheme, create one
                if (endpoint is null)
                {
                    builder.WithEndpoint(scheme, e =>
                    {
                        e.UriScheme = scheme;
                        adjustTransport(e);

                        // Keep track of the default https endpoint so we can exclude it from HTTPS_PORTS & Kestrel env vars
                        if (scheme == "https")
                        {
                            launchDefaults.DefaultHttpsEndpoint = e;
                        }
                    },
                    createIfNotExists: true);

                    endpoint = GetEndpoint(scheme)!;
                }

                return endpoint;
            }

            var httpEndpoint = GetOrCreateEndpointForScheme("http");
            var httpsEndpoint = GetOrCreateEndpointForScheme("https");

            // We make sure that the http and https endpoints have the same target port
            var defaultEndpointTargetPort = httpEndpoint.TargetPort ?? httpsEndpoint.TargetPort;
            httpEndpoint.TargetPort = httpsEndpoint.TargetPort = defaultEndpointTargetPort;
        }

        return builder;
    }

    /// <summary>
    /// Configures how many replicas of the project should be created for the project.
    /// </summary>
    /// <param name="builder">The project resource builder.</param>
    /// <param name="replicas">The number of replicas.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// When this method is applied to a project resource it will configure the app host to start multiple instances
    /// of the application based on the specified number of replicas. By default the app host automatically starts a
    /// reverse proxy for each process. When <see cref="WithReplicas(IResourceBuilder{ProjectResource}, int)"/> is
    /// used the reverse proxy will load balance traffic between the replicas.
    /// </para>
    /// <para>
    /// This capability can be useful when debugging scale out scenarios to ensure state is appropriately managed
    /// within a cluster of instances.
    /// </para>
    /// <example>
    /// Start multiple instances of a legacy <see cref="ProjectResource"/>.
    /// For <c>AddDotnetProject</c> resources, use the overload from <c>Aspire.Hosting.Dotnet</c>.
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddProject&lt;Projects.InventoryService&gt;("inventoryservice")
    ///        .WithReplicas(3);
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks />
    [AspireExport]
    public static IResourceBuilder<ProjectResource> WithReplicas(this IResourceBuilder<ProjectResource> builder, int replicas)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.WithAnnotation(new ReplicaAnnotation(replicas));
        return builder;
    }

    /// <summary>
    /// Configures the project to disable forwarded headers when being published.
    /// </summary>
    /// <param name="builder">The project resource builder.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// By default Aspire assumes that .NET applications which expose endpoints should be configured to
    /// use forwarded headers. This is because most typical cloud native deployment scenarios involve a reverse
    /// proxy which translates an external endpoint hostname to an internal address.
    /// </para>
    /// <para>
    /// To enable forwarded headers the <c>ASPNETCORE_FORWARDEDHEADERS_ENABLED</c> variable is injected
    /// into the project and set to true. If the <see cref="DisableForwardedHeaders(IResourceBuilder{ProjectResource})"/>
    /// extension is used this environment variable will not be set.
    /// </para>
    /// <example>
    /// Disable forwarded headers for a legacy <see cref="ProjectResource"/>.
    /// For <c>AddDotnetProject</c> resources, use the overload from <c>Aspire.Hosting.Dotnet</c>.
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddProject&lt;Projects.InventoryService&gt;("inventoryservice")
    ///        .DisableForwardedHeaders();
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks />
    [AspireExport]
    public static IResourceBuilder<ProjectResource> DisableForwardedHeaders(this IResourceBuilder<ProjectResource> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.WithAnnotation<DisableForwardedHeadersAnnotation>(ResourceAnnotationMutationBehavior.Replace);
        return builder;
    }

    /// <summary>
    /// Set a filter that determines if environment variables are injected for a given endpoint.
    /// By default, all endpoints are included (if this method is not called).
    /// </summary>
    /// <param name="builder">The project resource builder.</param>
    /// <param name="filter">The filter callback that returns true if and only if the endpoint should be included.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    [AspireExportIgnore(Reason = "Uses Func<EndpointAnnotation, bool> which is not ATS-compatible. " +
        "The ATS-friendly implementation is in src/Aspire.Hosting/Ats/CoreExports.cs and accepts endpoint names instead of a predicate.")]
    public static IResourceBuilder<ProjectResource> WithEndpointsInEnvironment(
        this IResourceBuilder<ProjectResource> builder, Func<EndpointAnnotation, bool> filter)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(filter);

        builder.Resource.Annotations.Add(new EndpointEnvironmentInjectionFilterAnnotation(filter));

        return builder;
    }

    /// <summary>
    /// Adds support for containerizing this <see cref="ProjectResource"/> during deployment.
    /// The resulting container image is built, and when the optional <paramref name="configure"/> action is provided,
    /// it is used to configure the container resource.
    /// </summary>
    /// <ats-summary>Publishes a project as a Docker file with optional container configuration</ats-summary>
    /// <remarks>
    /// When the executable resource is converted to a container resource, the arguments to the executable
    /// are not used. This is because arguments to the project often contain physical paths that are not valid
    /// in the container. The container can be set up with the correct arguments using the <paramref name="configure"/> action.
    /// </remarks>
    /// <typeparam name="T">Type of executable resource</typeparam>
    /// <param name="builder">Resource builder</param>
    /// <param name="configure">Optional action to configure the container resource</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport("publishProjectAsDockerFileWithConfigure", MethodName = "publishAsDockerFile", RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<T> PublishAsDockerFile<T>(this IResourceBuilder<T> builder, Action<IResourceBuilder<ContainerResource>>? configure = null)
        where T : ProjectResource
    {
        if (!builder.ApplicationBuilder.ExecutionContext.IsPublishMode)
        {
            return builder;
        }

        // Check if this resource has already been converted to a container resource.
        // This makes the method idempotent - multiple calls won't cause errors.
        if (builder.ApplicationBuilder.TryCreateResourceBuilder<ProjectContainerResource>(builder.Resource.Name, out var existingBuilder))
        {
            // Resource has already been converted, just invoke the configure callback if provided
            configure?.Invoke(existingBuilder);
            return builder;
        }

        // The implementation here is less than ideal, but we don't have a clean way of building resource types
        // that change their behavior based on the context. In this case, we want to change the behavior of the
        // resource from a ProjectResource to a ContainerResource. We do this by removing the ProjectResource
        // from the application model and adding a new ContainerResource in its place in publish mode.

        // There are still dangling references to the original ProjectResource in the application model, but
        // in publish mode, it won't be used. This is a limitation of the current design.
        builder.ApplicationBuilder.Resources.Remove(builder.Resource);

        var container = new ProjectContainerResource(builder.Resource);
        var cb = builder.ApplicationBuilder.AddResource(container);
        // WithImage makes this a container resource (adding the annotation)
        cb.WithImage(builder.Resource.Name);

        var projectFilePath = builder.Resource.GetProjectMetadata().ProjectPath;
        var projectDirectoryPath = Path.GetDirectoryName(projectFilePath) ?? throw new InvalidOperationException($"Unable to get directory name for {projectFilePath}");

        cb.WithDockerfile(contextPath: projectDirectoryPath);
        // Arguments to the executable often contain physical paths that are not valid in the container
        // Clear them out so that the container can be set up with the correct arguments
        cb.WithArgs(c => c.Args.Clear());

        // Configure default http/https endpoints for the container
        // Note that we set the target port to 8080 (if not already set), which is the port used in the ASP.NET base images
        cb.WithEndpoint("http", e => e.TargetPort ??= 8080, createIfNotExists: false);
        cb.WithEndpoint("https", e => e.TargetPort ??= 8080, createIfNotExists: false);

        configure?.Invoke(cb);

        // Even through we're adding a ContainerResource
        // update the manifest publishing callback on the original ProjectResource
        // so that the container resource is written to the manifest
        return builder.WithManifestPublishingCallback(context =>
            context.WriteContainerAsync(container));
    }

    private static IConfiguration GetConfiguration(IResource projectResource)
    {
        var projectMetadata = projectResource.GetProjectMetadata();

        // For testing
        if (projectMetadata.Configuration is { } configuration)
        {
            return configuration;
        }

        var projectDirectoryPath = Path.GetDirectoryName(projectMetadata.ProjectPath)!;
        var env = Environment.GetEnvironmentVariable(KnownAspNetCoreConfigNames.Environment) ?? Environment.GetEnvironmentVariable(KnownAspNetCoreConfigNames.DotNetEnvironment);
        var appSettingsPath = Path.Combine(projectDirectoryPath, "appsettings.json");
        var appSettingsEnvironmentPath = Path.Combine(projectDirectoryPath, $"appsettings.{env}.json");
        // .NET 10 introduced support for application-specific settings files: https://github.com/dotnet/runtime/pull/116987
        var appFileName = Path.GetFileName(projectDirectoryPath);
        var appNameSettingsPath = Path.Combine(projectDirectoryPath, $"{appFileName}.settings.json");
        var appNameSettingsEnvironmentPath = Path.Combine(projectDirectoryPath, $"{appFileName}.settings.{env}.json");

        var configBuilder = new ConfigurationBuilder();
        configBuilder.AddJsonFile(appSettingsPath, optional: true);
        configBuilder.AddJsonFile(appSettingsEnvironmentPath, optional: true);
        configBuilder.AddJsonFile(appNameSettingsPath, optional: true);
        configBuilder.AddJsonFile(appNameSettingsEnvironmentPath, optional: true);
        return configBuilder.Build();
    }

    /// <summary>
    /// Creates a hidden rebuilder resource that runs 'dotnet build' on demand via the rebuild command.
    /// </summary>
    private static void AddRebuilderResource<TProjectResource>(
        IResourceBuilder<TProjectResource> builder,
        TProjectResource projectResource,
        ProjectLaunchDefaultsAnnotation launchDefaults)
        where TProjectResource : class, IResource
    {
        var projectMetadata = projectResource.GetProjectMetadata();
        var rebuilderName = $"{projectResource.Name}-rebuilder";
        var rebuilder = new ProjectRebuilderResource(rebuilderName, projectResource, projectMetadata.ProjectPath);
        rebuilder.Annotations.Add(NameValidationPolicyAnnotation.None);
        var rebuilderBuilder = builder.ApplicationBuilder.AddResource(rebuilder);

        rebuilderBuilder
            .WithArgs(context =>
            {
                context.Args.Add("build");
                context.Args.Add(projectMetadata.ProjectPath);

                if (!string.IsNullOrEmpty(launchDefaults.BuildConfiguration))
                {
                    context.Args.Add("--configuration");
                    context.Args.Add(launchDefaults.BuildConfiguration);
                }

                // Rebuild into the same artifacts path the project is launched from. Only legacy ProjectResource
                // launches forward the AppHost's global artifacts path, see ExecutableLaunchRecipe.
                var options = context.ExecutionContext.Services.GetRequiredService<DistributedApplicationOptions>();
                if (projectResource is ProjectResource && !string.IsNullOrEmpty(options.GlobalArtifactsPath))
                {
                    context.Args.Add("--artifacts-path");
                    context.Args.Add(options.GlobalArtifactsPath);
                }
            })
            .WithAnnotation(new ExplicitStartupAnnotation())
            .WithAnnotation(new ExcludeLifecycleCommandsAnnotation())
            .ExcludeFromManifest()
            .WithHidden()
            .WithInitialState(new CustomResourceSnapshot
            {
                ResourceType = "Executable",
                State = KnownResourceStates.NotStarted,
                Properties = [],
            });
    }

    private static void SetAspNetCoreUrls<T>(this IResourceBuilder<T> builder)
        where T : IResourceWithEnvironment, IResourceWithEndpoints
    {
        builder.WithEnvironment(context =>
        {
            if (context.EnvironmentVariables.ContainsKey(KnownAspNetCoreConfigNames.Urls))
            {
                // If the user has already set ASPNETCORE_URLS, we don't want to override it.
                return;
            }

            var aspnetCoreUrls = new ReferenceExpressionBuilder();

            var processedHttpsPort = false;
            var first = true;

            // Turn http and https endpoints into a single ASPNETCORE_URLS environment variable.
            foreach (var e in builder.Resource.GetEndpoints().Where(builder.Resource.ShouldInjectEndpointEnvironment))
            {
                if (!first)
                {
                    aspnetCoreUrls.AppendLiteral(";");
                }

                if (!processedHttpsPort && e.EndpointAnnotation.UriScheme == "https")
                {
                    // Add the environment variable for the HTTPS port if we have an HTTPS service. This will make sure the
                    // HTTPS redirection middleware avoids redirecting to the internal port.
                    context.EnvironmentVariables[KnownAspNetCoreConfigNames.HttpsPort] = e.Property(EndpointProperty.Port);

                    processedHttpsPort = true;
                }

                aspnetCoreUrls.Append($"{e.Property(EndpointProperty.Scheme)}://{e.EndpointAnnotation.TargetHost}:{e.Property(EndpointProperty.TargetPort)}");
                first = false;
            }

            if (!aspnetCoreUrls.IsEmpty)
            {
                // Combine into a single expression
                context.EnvironmentVariables[KnownAspNetCoreConfigNames.Urls] = aspnetCoreUrls.Build();
            }
        });
    }

    private static void SetBothPortsEnvVariables<T>(this IResourceBuilder<T> builder, ProjectLaunchDefaultsAnnotation launchDefaults)
        where T : IResourceWithEnvironment, IResourceWithEndpoints
    {
        builder.WithEnvironment(context =>
        {
            builder.SetOnePortsEnvVariable(context, launchDefaults, "HTTP_PORTS", "http");
            builder.SetOnePortsEnvVariable(context, launchDefaults, "HTTPS_PORTS", "https");
        });
    }

    private static void SetOnePortsEnvVariable<T>(this IResourceBuilder<T> builder, EnvironmentCallbackContext context, ProjectLaunchDefaultsAnnotation launchDefaults, string portEnvVariable, string scheme)
        where T : IResourceWithEnvironment, IResourceWithEndpoints
    {
        if (context.EnvironmentVariables.ContainsKey(portEnvVariable))
        {
            // If the user has already set that variable, we don't want to override it.
            return;
        }

        var ports = new ReferenceExpressionBuilder();
        var firstPort = true;

        // Turn endpoint ports into a single environment variable
        foreach (var e in builder.Resource.GetEndpoints().Where(builder.Resource.ShouldInjectEndpointEnvironment))
        {
            // Skip the default https endpoint because the container likely won't be set up to listen on https (e.g. ACA case)
            if (e.EndpointAnnotation.UriScheme == scheme && e.EndpointAnnotation != launchDefaults.DefaultHttpsEndpoint)
            {
                Debug.Assert(!e.EndpointAnnotation.FromLaunchProfile, "Endpoints from launch profile should never make it here");

                if (!firstPort)
                {
                    ports.AppendLiteral(";");
                }

                ports.Append($"{e.Property(EndpointProperty.TargetPort)}");
                firstPort = false;
            }
        }

        if (!firstPort)
        {
            context.EnvironmentVariables[portEnvVariable] = ports.Build();
        }
    }

    private static void SetKestrelUrlOverrideEnvVariables<T>(this IResourceBuilder<T> builder, ProjectLaunchDefaultsAnnotation launchDefaults)
        where T : IResourceWithEnvironment, IResourceWithEndpoints
    {
        builder.WithEnvironment(context =>
        {
            // If there are any Kestrel endpoints, we need to override all endpoints, even if they
            // don't come from Kestrel. This is because having Kestrel endpoints overrides everything
            if (launchDefaults.HasKestrelEndpoints)
            {
                foreach (var e in builder.Resource.GetEndpoints().Where(builder.Resource.ShouldInjectEndpointEnvironment))
                {
                    // Skip the default https endpoint because the container likely won't be set up to listen on https (e.g. ACA case)
                    if (e.EndpointAnnotation == launchDefaults.DefaultHttpsEndpoint)
                    {
                        continue;
                    }

                    // In Run mode, we keep the original Kestrel config host.
                    // In Publish mode, we always use *, so it can work in a container (where localhost wouldn't work).
                    var host = builder.ApplicationBuilder.ExecutionContext.IsRunMode &&
                        launchDefaults.KestrelEndpointAnnotationHosts.TryGetValue(e.EndpointAnnotation, out var kestrelHost) ? kestrelHost : "*";

                    var url = ReferenceExpression.Create($"{e.EndpointAnnotation.UriScheme}://{host}:{e.Property(EndpointProperty.TargetPort)}");

                    // We use special config system environment variables to perform the override.
                    context.EnvironmentVariables[$"Kestrel__Endpoints__{e.EndpointAnnotation.Name}__Url"] = url;
                }
            }
        });
    }

    private static string ParseKestrelHost(string host)
    {
        if (EndpointHostHelpers.IsLocalhost(host))
        {
            // Localhost is used as-is rather than being resolved to a specific loopback IP address.
            return "localhost";
        }
        return host;
    }

    // Allows us to mirror annotations from ProjectContainerResource to ContainerResource
    private sealed class ProjectContainerResource(ProjectResource pr) : ContainerResource(pr.Name)
    {
        public override ResourceAnnotationCollection Annotations => pr.Annotations;
    }
}
