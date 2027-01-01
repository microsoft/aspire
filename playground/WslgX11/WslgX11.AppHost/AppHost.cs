// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Experiment: display Linux GUI apps running in containers on the Windows desktop through the WSLg X server of an
// existing WSL distro. Defaults to ASPIRE_CONTAINER_RUNTIME=wslc in launchSettings.json. It only uses runtime-agnostic
// Aspire features (named volumes, the container tunnel, and developer certificate TLS), so Docker and Podman should
// work too, but only WSLc has been tested.
//
// Architecture:
//   1. `x11-host` (WSL executable) runs socat in the distro on 127.0.0.1:<port>, using TLS with the ASP.NET Core
//      developer certificate. It requires a per-AppHost bearer token before connecting to /tmp/.X11-unix/X0.
//   2. `x11` (sidecar container) listens on /tmp/.X11-unix/X0 inside a shared named volume and forwards each
//      connection with the token over TLS through the Aspire container tunnel to `x11-host`.
//   3. GUI containers mount that volume and use `DISPLAY=:0` with no entrypoint scripts or image-specific X11 glue.

var builder = DistributedApplication.CreateBuilder(args);

// The distro must have WSLg enabled and socat installed (`sudo apt install socat` on Ubuntu). Set
// Parameters:wsl-distro to use a distro other than the WSL default.
var distro = builder.AddParameter("wsl-distro").AsOptional();

var x11 = builder.AddWslgX11("x11", distro);

builder.AddDockerfile("xclock", "containers", "xclock.Dockerfile")
    .WithX11Display(x11);

// VS Code desktop is a large image, so start it on demand from the dashboard.
builder.AddDockerfile("vscode", "containers", "vscode.Dockerfile")
    .WithX11Display(x11)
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
