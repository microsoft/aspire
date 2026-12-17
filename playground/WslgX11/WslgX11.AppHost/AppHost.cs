// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Experiment: display Linux GUI apps running in WSLc containers on the Windows desktop through the
// WSLg X server of an existing WSL distro. Run with ASPIRE_CONTAINER_RUNTIME=wslc (set in launchSettings.json).
//
// WSLg runs XWayland in the distro's WSL VM and exposes it only as the Unix socket /tmp/.X11-unix/X0.
// WSLc containers can't see that socket, so socat in the distro bridges it to a TCP listener on 127.0.0.1.
// WSL (NAT networking mode) forwards that loopback listener to the same port on Windows 127.0.0.1, which makes
// it a host endpoint that the Aspire container tunnel can expose on the container network.

var builder = DistributedApplication.CreateBuilder(args);

// The distro must have WSLg enabled and socat installed (`sudo apt install socat` on Ubuntu).
var distro = builder.Configuration["WslgX11:Distro"] ?? "Ubuntu";

// The endpoint has no fixed port so Aspire allocates one per AppHost (persisted across runs, or randomized with
// --isolated). That lets AppHosts from multiple worktrees run side by side instead of competing for X11's
// conventional port 6000. The endpoint is not proxied, so the allocated port is the port socat listens on.
var x11 = builder.AddExecutable("x11", "wsl.exe", ".")
    .WithEndpoint(name: "x11", scheme: "tcp", isProxied: false)
    // WSL only forwards IPv4 loopback for a listener bound to 127.0.0.1, while "localhost" resolves to ::1 first
    // on Windows. Target the IPv4 address so the tunnel doesn't depend on dual-stack fallback.
    .WithEndpoint("x11", endpoint => endpoint.TargetHost = "127.0.0.1");

var x11Endpoint = x11.GetEndpoint("x11");

x11.WithArgs(context =>
{
    context.Args.Add("-d");
    context.Args.Add(distro);
    context.Args.Add("--exec");
    context.Args.Add("socat");
    context.Args.Add(ReferenceExpression.Create(
        $"TCP-LISTEN:{x11Endpoint.Property(EndpointProperty.TargetPort)},bind=127.0.0.1,reuseaddr,fork"));
    context.Args.Add("UNIX-CONNECT:/tmp/.X11-unix/X0");
});

// containers/x11-display.sh turns X11_HOST/X11_PORT into DISPLAY because the tunnel port on the container
// network is allocated by DCP and X11 encodes the TCP port as 6000 + display number.
builder.AddDockerfile("xclock", "containers", "xclock.Dockerfile")
    .WithEnvironment("X11_HOST", $"{x11Endpoint.Property(EndpointProperty.Host)}")
    .WithEnvironment("X11_PORT", $"{x11Endpoint.Property(EndpointProperty.Port)}")
    .WaitFor(x11);

// VS Code desktop is a large image, so start it on demand from the dashboard.
builder.AddDockerfile("vscode", "containers", "vscode.Dockerfile")
    .WithEnvironment("X11_HOST", $"{x11Endpoint.Property(EndpointProperty.Host)}")
    .WithEnvironment("X11_PORT", $"{x11Endpoint.Property(EndpointProperty.Port)}")
    .WaitFor(x11)
    .WithExplicitStart();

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
