// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

// Experiment: display Linux GUI apps running in WSLc containers on the Windows desktop through the
// WSLg X server of an existing WSL distro. Run with ASPIRE_CONTAINER_RUNTIME=wslc (set in launchSettings.json).
//
// WSLg runs XWayland in the distro's WSL VM and exposes it only as the Unix socket /tmp/.X11-unix/X0.
// WSLc containers can't see that socket, so socat in the distro bridges it to a TCP listener on 127.0.0.1.
// WSL (NAT networking mode) forwards that loopback listener to the same port on Windows 127.0.0.1, which makes
// it a host endpoint that the Aspire container tunnel can expose on the container network.

var builder = DistributedApplication.CreateBuilder(args);

// The distro must have WSLg enabled and socat installed (`sudo apt install socat` on Ubuntu). Set
// Parameters:wsl-distro to use a distro other than the WSL default.
var distro = builder.AddParameter("wsl-distro").AsOptional();

// The endpoint has no fixed port so Aspire allocates one per AppHost (persisted across runs, or randomized with
// --isolated). That lets AppHosts from multiple worktrees run side by side instead of competing for X11's
// conventional port 6000. The endpoint is not proxied, so the allocated port is the port socat listens on.
var x11 = builder.AddWslExecutable("x11", "socat", distro)
    // WSLg exposes its XWayland server as this socket. It's missing when GUI support is disabled
    // (guiApplications=false in .wslconfig), and socat would still accept connections without it.
    .WithWslRequirement(
        "test -S /tmp/.X11-unix/X0",
        "The WSLg X11 socket /tmp/.X11-unix/X0 was not found. Make sure WSLg is enabled (guiApplications=true in .wslconfig). See https://github.com/microsoft/wslg.")
    .WithEndpoint(name: "x11", scheme: "tcp", isProxied: false)
    // WSL only forwards IPv4 loopback for a listener bound to 127.0.0.1, while "localhost" resolves to ::1 first
    // on Windows. Target the IPv4 address so the tunnel doesn't depend on dual-stack fallback.
    .WithEndpoint("x11", endpoint => endpoint.TargetHost = "127.0.0.1");

var x11Endpoint = x11.GetEndpoint("x11");

x11.WithArgs(
    ReferenceExpression.Create($"TCP-LISTEN:{x11Endpoint.Property(EndpointProperty.TargetPort)},bind=127.0.0.1,reuseaddr,fork"),
    "UNIX-CONNECT:/tmp/.X11-unix/X0");

// DCP reports the executable as running as soon as wsl.exe starts, but socat only becomes reachable through
// WSL localhost forwarding after the distro has booted (several seconds when the distro is stopped). Probe the
// Windows-side listener so WaitFor(x11) holds X clients until the bridge is reachable, rather than having their
// first connection stall in the container tunnel until socat starts listening.
// Each probe makes socat open and immediately close an X connection, which the X server ignores.
builder.Services.AddHealthChecks().AddAsyncCheck("x11-bridge", async cancellationToken =>
{
    using var client = new TcpClient();
    try
    {
        await client.ConnectAsync(IPAddress.Loopback, x11Endpoint.Port, cancellationToken);
        return HealthCheckResult.Healthy();
    }
    catch (SocketException ex)
    {
        return HealthCheckResult.Unhealthy($"socat isn't reachable on 127.0.0.1:{x11Endpoint.Port} through WSL localhost forwarding yet.", ex);
    }
});

x11.WithHealthCheck("x11-bridge");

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
