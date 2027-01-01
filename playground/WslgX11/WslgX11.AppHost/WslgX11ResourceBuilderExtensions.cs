// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRECERTIFICATES001

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

internal static class WslgX11ResourceBuilderExtensions
{
    private const string X11SocketDirectory = "/tmp/.X11-unix";

    /// <summary>
    /// Adds a bridge that exposes the WSLg X server of a WSL distribution to containers as <c>/tmp/.X11-unix/X0</c>.
    /// </summary>
    /// <param name="builder">The distributed application builder.</param>
    /// <param name="name">The name of the sidecar container resource to pass to <see cref="WithX11Display{T}"/>.</param>
    /// <param name="distribution">
    /// An optional parameter naming the WSL distribution with WSLg and <c>socat</c>; empty or unset uses the default
    /// distribution.
    /// </param>
    /// <returns>A resource builder for the X11 sidecar container.</returns>
    [AspireExportIgnore(Reason = "WSLg playground helper; not intended for ATS export.")]
    public static IResourceBuilder<ContainerResource> AddWslgX11(
        this IDistributedApplicationBuilder builder,
        [ResourceName] string name,
        IResourceBuilder<ParameterResource>? distribution = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var hostResourceName = $"{name}-host";
        var healthCheckKey = $"{hostResourceName}-tls";

        // WSLg launches Xwayland with `-ac` (no X11 access control), and 127.0.0.1 on Windows is shared by every
        // local user session, so the bridge requires a per-AppHost bearer token sent as the first line of each TLS
        // stream before connecting to WSLg. The value is generated once and saved to the AppHost's user secrets.
        var token = ParameterResourceBuilderExtensions.CreateDefaultPasswordParameter(builder, $"{name}-token", special: false);

        // The endpoint has no fixed port so Aspire allocates one per AppHost (persisted across runs, or randomized
        // with --isolated), allowing multiple worktrees to run side by side.
        var hostBridge = builder.AddWslExecutable(hostResourceName, "sh", distribution)
            .WithWslRequirement(
                "command -v socat >/dev/null 2>&1",
                "'socat' was not found on the PATH. Install the package that provides it in the distribution (for example, 'sudo apt install socat').")
            // WSLg exposes its XWayland server as this socket. It's missing when GUI support is disabled
            // (guiApplications=false in .wslconfig), and socat would still accept connections without it.
            .WithWslRequirement(
                $"test -S {X11SocketDirectory}/X0",
                $"The WSLg X11 socket {X11SocketDirectory}/X0 was not found. Make sure WSLg is enabled (guiApplications=true in .wslconfig). See https://github.com/microsoft/wslg.")
            // WSL only forwards IPv4 loopback for a listener bound to 127.0.0.1, while "localhost" resolves to ::1
            // first on Windows. Target 127.0.0.1 explicitly so the tunnel doesn't depend on dual-stack fallback.
            .WithEndpoint(name: "x11", scheme: "tcp", isProxied: false)
            .WithEndpoint("x11", endpoint => endpoint.TargetHost = "127.0.0.1")
            .WithWslEnvironment("X11_TOKEN", token)
            .WithHttpsDeveloperCertificate();

        var hostEndpoint = hostBridge.GetEndpoint("x11");

        // `read` consumes the stream one byte at a time up to the token's newline, so the exec'd socat forwards the
        // remaining raw X11 protocol bytes untouched. A connection with a missing or wrong token is closed without
        // ever reaching WSLg. Stream shape:
        //   <X11_TOKEN>\n<X11 connection setup and requests...>
        // socat splits addresses on ':', so the colon in the nested UNIX-CONNECT address is escaped as '\:'.
        // X11 is dominated by small synchronous round trips, so `nodelay` disables Nagle's algorithm (as X client
        // libraries do on their own TCP connections), and `-b 65536` raises socat's default 8 KiB transfer size
        // to reduce syscalls for large image uploads.
        // The lines are joined explicitly because a raw string literal would pick up CRLF from a Windows checkout,
        // and sh treats the trailing '\r' as part of each command.
        string[] bridgeScript =
        [
            """[ -n "${X11_TOKEN:-}" ] || { echo "X11_TOKEN was not forwarded into the WSL distribution." >&2; exit 1; }""",
            """[ -n "${2:-}" ] || { echo "No HTTPS developer certificate is available. Run 'aspire certs trust' and restart the AppHost." >&2; exit 1; }""",
            """cert=$(wslpath -u "$2") || exit 1""",
            """exec socat -b 65536 "OPENSSL-LISTEN:$1,bind=127.0.0.1,cert=$cert,verify=0,reuseaddr,fork,nodelay" 'SYSTEM:IFS= read -r token && [ "$token" = "$X11_TOKEN" ] && exec socat -b 65536 STDIO UNIX-CONNECT\:/tmp/.X11-unix/X0 || { echo "Rejected an X11 bridge connection without a valid token." >&2; exit 0; }'"""
        ];

        hostBridge.WithArgs(
            "-c",
            string.Join('\n', bridgeScript),
            "sh",
            hostEndpoint.Property(EndpointProperty.TargetPort));

        // The certificate callback runs after the arguments above, so the PEM path becomes "$2". It only runs when a
        // developer certificate exists; the script reports a missing certificate otherwise. The PEM is written to the
        // DCP session directory, which is only accessible to the current user.
        hostBridge.WithHttpsCertificateConfiguration(context =>
        {
            context.Arguments.Add(context.CertificateWithKeyPath);
            return Task.CompletedTask;
        });

        // DCP reports the executable as running as soon as wsl.exe starts, before a stopped distribution finishes
        // booting. Probe the full path (TLS, token, and WSLg) so WaitFor holds the sidecar until X11 connections
        // will succeed, and so the resource turns unhealthy if WSLg stops later. The timeout bounds the TLS handshake
        // and X11 setup reply: a listener that accepts the connection but never answers (a hung Xwayland, or another
        // user's listener on the port) is reported unhealthy instead of stalling health monitoring.
        builder.Services.AddHealthChecks().Add(new HealthCheckRegistration(
            healthCheckKey,
            services => new X11BridgeHealthCheck(hostEndpoint, token, services.GetRequiredService<IDeveloperCertificateService>()),
            failureStatus: null,
            tags: null,
            timeout: TimeSpan.FromSeconds(10)));

        hostBridge.WithHealthCheck(healthCheckKey);

        // Named volumes live on the container VM's Linux filesystem for WSLc, Docker Desktop, and Podman, so a Unix
        // socket created by the sidecar is usable by every container that mounts the same volume.
        var sidecar = builder.AddDockerfile(name, "containers", "x11-sidecar.Dockerfile");
        var volumeName = VolumeNameGenerator.Generate(sidecar, "x11-unix");

        sidecar
            .WithVolume(volumeName, X11SocketDirectory)
            .WithEnvironment("X11_HOST", hostEndpoint.Property(EndpointProperty.Host))
            .WithEnvironment("X11_PORT", hostEndpoint.Property(EndpointProperty.Port))
            .WithEnvironment(context => context.EnvironmentVariables["X11_TOKEN"] = token)
            // Verify the bridge against the bundle of Aspire-trusted developer certificates that Aspire adds to the
            // container, rather than every system root.
            .WithCertificateTrustConfiguration(context =>
            {
                context.EnvironmentVariables["X11_CA_FILE"] = context.CertificateBundlePath;
                return Task.CompletedTask;
            })
            .WithAnnotation(new WslgX11VolumeAnnotation(volumeName))
            .WaitFor(hostBridge);

        return sidecar;
    }

    /// <summary>
    /// Mounts the X11 socket volume from <paramref name="x11"/> and sets <c>DISPLAY=:0</c> on the container.
    /// </summary>
    [AspireExportIgnore(Reason = "WSLg playground helper; not intended for ATS export.")]
    public static IResourceBuilder<T> WithX11Display<T>(
        this IResourceBuilder<T> builder,
        IResourceBuilder<ContainerResource> x11)
        where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(x11);

        if (!x11.Resource.TryGetLastAnnotation<WslgX11VolumeAnnotation>(out var volumeAnnotation))
        {
            throw new InvalidOperationException($"Resource '{x11.Resource.Name}' was not created with {nameof(AddWslgX11)}.");
        }

        // The sidecar has no Aspire health check (its Dockerfile HEALTHCHECK doesn't gate WaitFor), so this waits only
        // until the sidecar is running and its bridge dependency is healthy. The sidecar binds the socket within
        // milliseconds of starting, well before a dependent container finishes starting, so no separate readiness
        // probe is used.
        return builder
            .WithVolume(volumeAnnotation.VolumeName, X11SocketDirectory)
            .WithEnvironment("DISPLAY", ":0")
            .WaitFor(x11);
    }

    private sealed class WslgX11VolumeAnnotation(string volumeName) : IResourceAnnotation
    {
        public string VolumeName { get; } = volumeName;
    }

    private sealed class X11BridgeHealthCheck(
        EndpointReference endpoint,
        ParameterResource token,
        IDeveloperCertificateService developerCertificateService) : IHealthCheck
    {
        // X11 connection setup request with no authorization: byte order 'l' (little-endian), unused byte,
        // protocol major 11 and minor 0, zero-length auth name and data, and two bytes of padding. The first byte
        // of the server's reply is 0 (Failed), 1 (Success), or 2 (Authenticate).
        // See https://www.x.org/releases/X11R7.7/doc/xproto/x11protocol.html#Encoding::Connection_Setup.
        private static readonly byte[] s_connectionSetupRequest = [(byte)'l', 0, 11, 0, 0, 0, 0, 0, 0, 0, 0, 0];

        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            using var client = new TcpClient();
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, endpoint.Port, cancellationToken).ConfigureAwait(false);
                using var sslStream = new SslStream(client.GetStream());
                await sslStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    // Require the same developer certificate the sidecar trusts, so a listener that another local user
                    // started on this port first never receives the token.
                    RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                        certificate is not null &&
                        developerCertificateService.Certificates.Any(trusted => trusted.RawDataMemory.Span.SequenceEqual(certificate.GetRawCertData()))
                }, cancellationToken).ConfigureAwait(false);

                var tokenValue = await token.GetValueAsync(cancellationToken).ConfigureAwait(false);
                await sslStream.WriteAsync(Encoding.ASCII.GetBytes($"{tokenValue}\n"), cancellationToken).ConfigureAwait(false);
                await sslStream.WriteAsync(s_connectionSetupRequest, cancellationToken).ConfigureAwait(false);

                var status = new byte[1];
                var read = await sslStream.ReadAsync(status, cancellationToken).ConfigureAwait(false);

                // Close the TLS session and drain the rest of the setup reply until the bridge closes its side, so
                // socat sees an orderly shutdown instead of logging an SSL_shutdown warning for every probe.
                await sslStream.ShutdownAsync().ConfigureAwait(false);
                using (var drainTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    drainTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                    var drain = new byte[4096];
                    while (await sslStream.ReadAsync(drain, drainTimeout.Token).ConfigureAwait(false) > 0)
                    {
                    }
                }

                return read == 1 && status[0] == 1
                    ? HealthCheckResult.Healthy()
                    : HealthCheckResult.Unhealthy(read == 0
                        ? "The X11 bridge closed the connection before WSLg replied."
                        : $"WSLg rejected the X11 connection setup (status {status[0]}).");
            }
            catch (AuthenticationException ex)
            {
                return HealthCheckResult.Unhealthy(
                    $"The listener on 127.0.0.1:{endpoint.Port} didn't present the Aspire developer certificate.",
                    ex);
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                return HealthCheckResult.Unhealthy(
                    $"The X11 bridge isn't reachable on 127.0.0.1:{endpoint.Port} through WSL localhost forwarding yet.",
                    ex);
            }
        }
    }
}
