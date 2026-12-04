// The playground build imports Aspire.AppHost.Sdk from source.
/*
#:sdk Aspire.AppHost.Sdk
*/
#:property IsAspireHost=true
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=AspireWithNode.AppHost
#:property RootNamespace=AspireWithNode.AppHost
#:property AspirePlaygroundReferences=Aspire.Hosting.AppHost;Aspire.Hosting.Dotnet;Aspire.Hosting.Docker;Aspire.Hosting.JavaScript;Aspire.Hosting.Redis

#pragma warning disable ASPIRECERTIFICATES001

using Microsoft.Extensions.Hosting;

var builder = DistributedApplication.CreateBuilder(args);

builder.AddDockerComposeEnvironment("compose");

var pass = builder.AddParameter("pass", "p@ssw0rd1");

var cache = builder
    .AddRedis("cache")
    .WithPassword(pass);

var weatherapi = builder.AddDotnetProject("weatherapi", "../AspireWithNode.AspNetCoreApi/Program.cs");

var frontend = builder.AddJavaScriptApp("frontend", "../NodeFrontend", "watch")
    .WithPnpm()
    .WithReference(weatherapi)
    .WaitFor(weatherapi)
    .WithReference(cache)
    .WaitFor(cache)
    .WithHttpEndpoint(env: "PORT")
    .WithExternalHttpEndpoints()
    .PublishAsPackageScript("start");

var launchProfile = builder.Configuration["DOTNET_LAUNCH_PROFILE"];

if (builder.Environment.IsDevelopment() && launchProfile == "https")
{
    frontend
        .WithHttpsEndpoint(env: "HTTPS_PORT")
        .WithHttpsCertificateConfiguration(ctx =>
        {
            ctx.EnvironmentVariables["HTTPS_CERT_FILE"] = ctx.CertificatePath;
            ctx.EnvironmentVariables["HTTPS_CERT_KEY_FILE"] = ctx.KeyPath;
            return Task.CompletedTask;
        })
        .WithEnvironment(ctx =>
        {
            var httpsEndpoint = frontend.GetEndpoint("https");
            ctx.EnvironmentVariables["HTTPS_REDIRECT_PORT"] = httpsEndpoint.Property(EndpointProperty.Port);
        });
}

#if !SKIP_DASHBOARD_REFERENCE
// This project is only added in playground projects to support development/debugging
// of the dashboard. It is not required in end developer code. Comment out this code
// or build with `/p:SkipDashboardReference=true`, to test end developer
// dashboard launch experience, Refer to Directory.Build.props for the path to
// the dashboard binary (defaults to the Aspire.Dashboard bin output in the
// artifacts dir).
builder.AddDotnetProject(KnownResourceNames.AspireDashboard, "../../../src/Aspire.Dashboard/Aspire.Dashboard.csproj");
#endif

builder.Build().Run();
