#pragma warning disable ASPIRECSHARPAPPS001 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
#pragma warning disable ASPIRECERTIFICATES001 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
#pragma warning disable ASPIREDOTNETPROJECT001 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
#pragma warning disable CS0618 // This playground exercises substitution of legacy project resource types.

var builder = DistributedApplication.CreateBuilder(args);

var projectPath = new Projects.ResourceSubstitution_Api().ProjectPath;

// Normal project resource
// Overriding ports from launch settings to avoid conflicting with the substituted resource
builder.AddCSharpApp("project", projectPath)
    .WithEndpoint("http", x => x.Port = null)
    .WithEndpoint("https", x => x.Port = null)
    .WithHttpHealthCheck();

// A regular container resource, reusing the same image `container-from-project` (and friends) build from
// `projectPath`. WaitForSharedContainerImage both points this resource at that exact image (rather than
// hardcoding a name that can drift out of sync with what's actually published) and waits for the shared
// publisher so this doesn't race it and start before the image exists.
builder.AddContainer("container", "unused-placeholder-image")
    .WaitForSharedContainerImage(projectPath)
    .WithHttpEndpoint(targetPort: 8080, env: "ASPNETCORE_HTTP_PORTS")
    .WithHttpsEndpoint(targetPort: 8443, env: "ASPNETCORE_HTTPS_PORTS")
    .WithHttpHealthCheck()
    .WithHttpsCertificateConfiguration(ctx =>
    {
        ctx.EnvironmentVariables["Kestrel__Certificates__Default__Path"] = ctx.CertificatePath;
        ctx.EnvironmentVariables["Kestrel__Certificates__Default__KeyPath"] = ctx.KeyPath;
        if (ctx.Password is not null)
        {
            ctx.EnvironmentVariables["Kestrel__Certificates__Default__Password"] = ctx.Password;
        }

        return Task.CompletedTask;
    });

// A container resource, we change to running a project
// Including picking up ports from launch settings
builder.AddContainer("project-from-container", "doesnt-matter")
    .RunAsProject(projectPath)
    .WithHttpHealthCheck();

// RunAsContainer/RunAsTool work on any resource carrying project metadata, not just ProjectResource, so the
// same substitution logic is exercised below against all three ways of adding a .NET project: the regular
// generic AddProject<TProject>() (a real ProjectResource), AddCSharpApp (a ProjectResource subclass), and
// AddDotnetProject (an ExecutableResource that only carries project metadata for `dotnet run`).

// A regular ProjectResource that we run as a container
// Overriding ports as the launch settings port so as to not conflict with `project-from-container`
builder.AddProject<Projects.ResourceSubstitution_Api>("container-from-project")
    .WithEndpoint("http", x => x.Port = null)
    .WithEndpoint("https", x => x.Port = null)
    .WithHttpHealthCheck()
    .RunAsContainer();

// A CSharpAppResource (AddCSharpApp) that we run as a container
builder.AddCSharpApp("container-from-csharpapp", projectPath)
    .WithEndpoint("http", x => x.Port = null)
    .WithEndpoint("https", x => x.Port = null)
    .WithHttpHealthCheck()
    .RunAsContainer();

// A DotnetProjectResource (AddDotnetProject) that we run as a container
builder.AddDotnetProject("container-from-dotnetproject", projectPath)
    .WithEndpoint("http", x => x.Port = null)
    .WithEndpoint("https", x => x.Port = null)
    .WithHttpHealthCheck()
    .RunAsContainer();

// A regular ProjectResource that we run as a .NET tool
builder.AddProject<Projects.ResourceSubstitution_Api>("tool-from-project")
    .RunAsTool();

// A CSharpAppResource (AddCSharpApp) that we run as a .NET tool
builder.AddCSharpApp("tool-from-csharpapp", projectPath)
    .RunAsTool();

// A DotnetProjectResource (AddDotnetProject) that we run as a .NET tool
builder.AddDotnetProject("tool-from-dotnetproject", projectPath)
    .RunAsTool();

builder.Build().Run();