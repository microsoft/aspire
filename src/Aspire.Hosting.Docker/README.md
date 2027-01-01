# Docker hosting integration

Provides publishing extensions to Aspire for Docker Compose.

## Getting started

### Add the integration

From your AppHost directory, add the `Aspire.Hosting.Docker` integration with the Aspire CLI:

```bash
aspire add Aspire.Hosting.Docker
aspire add Aspire.Hosting.Dotnet
```

## Usage example

In the AppHost, add the environment:

**C#**

```csharp
builder.AddDockerComposeEnvironment("compose");
```

**TypeScript**

```typescript
await builder.addDockerComposeEnvironment("compose");
```

The dashboard container included in the published Compose file opts out of dashboard usage and error telemetry by default (`ASPIRE_DASHBOARD_TELEMETRY_OPTOUT=true`). This does not affect the application's OpenTelemetry data sent to the dashboard.

Browser-origin endpoint properties use overridable deployment inputs because a Compose service address does not identify its public browser address.
For example, `frontend.GetEndpoint("http").BrowserOrigins` reads `Parameters:frontend-http-BrowserOrigins` when preparing deployment.
The input accepts a comma-separated origin list; local URL customization is unchanged.
`frontend.GetEndpoint("http").PrimaryBrowserOrigin` uses a separate `Parameters:frontend-http-PrimaryBrowserOrigin` input containing a single origin, with the same localhost default rules.
External HTTP endpoints with an explicit published port default to `http://localhost:<published-port>` (or HTTPS for an HTTPS endpoint), not the service's container port.
External HTTP(S) endpoints without a known published port require an explicit input. Internal and non-HTTP(S) endpoint references are rejected.
Generated input names include a stable suffix for hyphenated endpoint names so different resource/endpoint combinations cannot share an input.

When publishing updates an existing `.env` file, Aspire preserves values written as either `KEY=value` or `KEY: value` and writes entries using `=`.

### URI-formatted values

When a reference uses `:uri`, `aspire deploy` writes a percent-encoded default to the deployment environment file. For example, `CACHE_PASSWORD_URI_ENCODED_DEFAULT` supplies the password for a Redis URL while Redis itself receives the original `CACHE_PASSWORD`.

If you override `CACHE_PASSWORD` in the shell, `aspire deploy` passes the encoded override to the Compose process without saving the shell password to disk. A nonempty `CACHE_PASSWORD_URI_ENCODED` in the shell takes precedence. Leave it unset or blank for automatic encoding.

`aspire publish` leaves new inputs blank. If you run Docker Compose manually, a missing or blank encoded input falls back to the original value for compatibility with existing URL-safe passwords. For passwords with reserved characters, set both values in `.env` and update them together when rotating the password.

```dotenv
CACHE_PASSWORD=Ab12/cd34
CACHE_PASSWORD_URI_ENCODED=Ab12%2Fcd34
```

Treat both values as secrets. Percent-encoding is reversible.

### Dashboard login after deployment

After `aspire deploy`, the deployment summary shows the dashboard's mapped host URL and a login entry based on the dashboard's configured frontend authentication:

- **Browser token** (the default): if the runtime exposes the dashboard logs and token output is enabled, run the Compose command from the output directory. It follows logs for the deployed dashboard service. When a login URL such as `http://localhost:18888/login?t=<token>` appears, copy the `t` query value into the login page at the mapped URL, then press Ctrl+C to stop following logs. The URL in the logs uses the container port, which can differ from the host port. If Compose doesn't specify a logging driver, the runtime's default decides whether logs are readable. If token output or container logging is disabled, configure `DASHBOARD__FRONTEND__BROWSERTOKEN` with a known token and redeploy instead.
- **OpenID Connect**: sign in with your identity provider at the mapped URL.
- **Unsecured or anonymous access**: open the mapped URL; no token is needed.
- **Unknown** (for example, values interpolated by Compose, dashboard config files, or env files): open the mapped URL and use the configured authentication method. The Compose command can retrieve a token if browser-token authentication, token output, and container logging are enabled.

Login entries appear only when the dashboard's browser container port is published over TCP, including through Compose customization, not for UDP bindings or telemetry-only endpoints. Links use the published host binding; wildcard bindings use `localhost`. Authentication guidance reflects the final serialized Compose settings. The deployment summary does not print the token or change dashboard authentication.

### Volumes

Use an environment variable so projects and executables can use a local Aspire store directory while Docker Compose mounts the published named volume:

**C#**

```csharp
builder.AddDotnetProject("api", "../Api/Api.csproj")
    .WithVolume("data", "/data", env: "DATA_PATH");
```

**TypeScript**

```typescript
const api = await builder.addNodeApp("api", "../api", "server.js");
await api.withVolume("/data", "data", "DATA_PATH");
```

In run mode, projects and executables receive a workload-scoped directory through `DATA_PATH`. Containers receive `/data` and use a local container volume. Named storage is preserved independently of resource lifetime: session resources stop with the AppHost and reuse their storage on the next run, while persistent resources can keep the compute instance alive. In the generated Compose service, all compute resource types receive `/data` and a named volume mounted at that path.

> [!NOTE]
> Docker Compose creates the named volume owned by `root`, so a service published as a non-root image cannot write to the mount without extra configuration. Aspire does not yet generate that configuration, so today the service has to run as a user that can write to the volume. Docker only seeds a named volume's contents and ownership from the image when the volume is empty, so pre-creating the target directory in your image fixes only the first run and has no effect once the volume holds data — which is exactly the reuse case described above. Tracked by [#19422](https://github.com/microsoft/aspire/issues/19422).

```shell
aspire publish -o docker-compose-artifacts
```

## Additional documentation

https://aspire.dev/integrations/gallery/
https://aspire.dev/integrations/compute/docker/

## Feedback & contributing

https://github.com/microsoft/aspire
