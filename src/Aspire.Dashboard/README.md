# Aspire Dashboard

The Aspire Dashboard is a browser-based app to view run-time information about your distributed application.

The dashboard shows:

- Resources that make up your app, such as .NET projects, executables and containers.
- Live console logs of resources.
- Live telemetry, such as structured logs, traces and metrics.

When the resource list is collapsed, click the resource name or **All resources** in the toolbar to open
the list below it. Selecting a resource closes the popup without expanding the sidebar.
Shift-click and Ctrl-click (Cmd-click on macOS) keep the popup open for multi-selection, including on resource groups.
Selecting **Select all** (or **All sources** in a standalone dashboard) always closes the popup.
The popup includes search, and a **Reset filters** button while any filter is set. Filter and grouping buttons are
available only in the sidebar or mobile drawer.

In **All resources > Overview**, select a status count such as **2 Not started**, or its segment in the
bar above the counts, to filter the resource list to that status. The selected count stays pressed. If
the resource list is collapsed, it stays closed; open it from the toolbar to see the matching resources.
The selection is reflected under **Filters > State**. The **Running** count includes running
resources that do not report **Unhealthy**. Under **State**, degraded resources have their own
**Running (Degraded)** checkbox, which the **Running** count also selects.
**Running (Degraded)** and **Running (Unhealthy)** appear only when there are matching running
resources. **Exited (Non-zero)** and **Finished (Non-zero)** also appear only when matching
resources exist. The picker and Status card use the same labels for these states.
Degraded and unhealthy running resources have a warning-colored status dot in the resource list.
Both non-zero states have a red one; plain **Exited** and
**Finished** cover zero or unreported exit codes.
**Need attention** selects these unhealthy and non-zero states along with **FailedToStart**,
**RuntimeUnhealthy**, **UnresolvedParameters**, and **ValueMissing** (including parameters that
need a value). Unread error logs do not affect status counts.
Custom states styled as success count as **Running**, and those styled as warning or error, such as
**Failed to Provision**, count as **Need attention**. Other custom states count as **Pending** when
marked in progress, and as **Unknown** otherwise. If the same state label is listed under
different Overview statuses, **State** shows a separate checkbox for each.
Select the count again or select **(All)** under **State** to clear the state filter without
changing your search or other filters. **(All)** clears an active status preset even if every
listed state is already checked. Counts can also be activated with Enter or Space.

## Grouping resources

Use **View options**, beside **Filters** in the resources pane, to group
the list by **Tags**, **Resource type**, or **State** under **Group by**. **None** restores the default nested resource list,
and the menu's **Child resources** section then expands or collapses every nested resource at once.
Click a group name to select its items together, or click its chevron to expand or collapse it.
This also works for sections like **Parameters** when grouping is set to **None**.
Ctrl-click (Cmd-click on macOS) a selected group to remove its items from the selection. Removing the last
selected items returns to **All resources** in Overview without restoring the previous selection.
Shift-click a row to select the visible range from the last selected item, including expanded **Parameters** rows.
Grouping adds no extra indentation; nested resources still indent under their parent in **None**.
Search matches group names as well as resources, and the grouping preference is remembered across navigation and reloads.
Tag grouping replaces the separate Tags navigation entry; resources with multiple tags appear under each tag,
with untagged resources initially listed last. Telemetry sources keep their ungrouped list.
The **...** menu on a group header lists commands for that group's resources. Telemetry sources do not
have an actions menu. Parameter commands are available on individual parameter rows, not as bulk actions.

When search and filters are clear, drag a group's header handle to move the entire group, or focus its
handle and press **Alt+Up** or **Alt+Down**. Group moves are saved per grouping mode in [dashboard preferences](#dashboard-preferences).
New groups follow the default sort. A saved move places the group on the chosen side of the original drop
target, using the other neighbor from the drop position if the target is missing.

With grouping set to **None** and no search or filters active, drag a resource's reorder handle to move it
before or after a sibling. Alternatively, focus the handle and press **Alt+Up** or **Alt+Down**.
Children stay under their parent. The ungrouped pane uses AppHost display priority for its default sort,
including for resources discovered after the dashboard opens. Resources with a priority of zero or no
priority are sorted by type and name. Grouped views do not use display priority.
Only custom moves are saved. The dashboard applies them to the current default order,
so new resources are still sorted normally. A move places the resource on the chosen side of the original
drop target. If the target is missing or no longer a sibling, the move falls back to the other neighbor
from the drop position. In `File` mode, moves are stored as plain JSON in the application's settings file.
In `Browser` mode, moves are stored in protected browser local storage. If the dashboard can no longer decrypt them,
it uses the default order. Routine key rotation does not reset saved moves as long as the keys that protected them remain available.
Persistent containers show a pin after their state and resource type.

Resource rows are muted when they do not apply to the current tab or have not sent that type of
telemetry. A visible **No logs**, **No traces**, **No metrics**, or **Not applicable** badge identifies the
reason without relying on color. Hover or focus the row for a fuller explanation of what is unsupported
or which telemetry is currently missing, and what selecting the resource will open. Muted rows remain selectable with the mouse
or keyboard; opening a telemetry view without data shows its existing empty state. Availability
updates as telemetry arrives, is cleared, or leaves the retention window, without changing the selection. If a selected resource
sends its first telemetry after its view is opened, that view stays scoped to the selected resource.
Trace availability includes client spans targeting a resource, even if that resource reports only
logs or metrics rather than spans of its own.

Selecting a parameter or telemetry source on Console logs keeps that view open and explains
that the selection does not produce console logs.

When all resources are selected, **Select all** has a filled accent background instead of
highlighting every row. Selecting individual resources restores their row highlights and clears
the button highlight; the all-resources scope and filters are unchanged.

In the modern dashboard's **All resources** view, Console Logs, Metrics, Structured Logs, and Traces exclude hidden resources unless
**View options > Show hidden resources** is enabled. The **Overview > Graph** view also follows this setting.
Direct Console Logs links to individual resources work regardless of this setting.
A trace that includes a visible resource still shows all its spans, including spans from hidden resources.

## Closing detail pages

Use the **Close view** (X) button at the top right of a detail page to return to its parent,
not the previous browser history entry. Resource and parameter details return to the resource overview.
Resource-scoped console logs, structured logs, traces and metrics return to the corresponding
unscoped view. Resource terminal views return to the resource overview.
Trace details return to the traces list with its resource selection and filters retained.
Meter and instrument detail routes return to their parent metrics view.
The same navigation works after opening a detail link directly or in a new tab; it does not stop resources
or close their terminal sessions.

On desktop, closing a detail page shows the resource list across the full canvas. Selecting a resource
opens its details and restores the normal sidebar width. There is no separate full-canvas toggle;
the normal sidebar can still be collapsed, reopened and resized.
Sidebar transitions use brief, eased motion and honor the system's reduced-motion preference.
Opening the collapsed sidebar picker scrolls the list just enough to show the first selected row
in list order, if it is present. Focus stays in the picker search box.
All main-tab content panels have a close button, including the all-resources overview and unscoped
console logs, terminals, structured logs, traces and metrics. **Select all** reopens the current tab's
content from the full-canvas list; on Overview, this shows the all-resources summary.
On layouts that use the resource dropdown (768px wide or narrower), use that dropdown instead of X
to open the resource drawer. Its filters and footer stay outside the scrolling resource list.

## Exporting the resource graph

In **Resources > Graph**, select **Export as Mermaid** in the graph controls to open a dialog showing the generated
Mermaid source. In the dialog footer, use **Copy to clipboard** to copy the source or **Download** to save it as `resources.mmd`.
Long lines wrap by default. Select **Disable word wrap** in the dialog header to view them on a single line.
The diagram includes the currently visible resources and their connections, respecting search, resource filters,
and the **Show hidden resources** setting. Parameters are not included. Resource labels match the dashboard graph,
including replica names; resource values, endpoints, and other configuration are not exported.

Paste the file contents into a `mermaid` code block in Markdown or open the file with a Mermaid-compatible viewer.
The export captures the graph at that moment; it does not include the interactive graph's layout or live state.

To export from the command line instead, run:

```bash
aspire resources --format mermaid >> file.txt
```

This exports a snapshot of the running AppHost's resources, excluding hidden resources by default. Use `--include-hidden`
to include them. The CLI also accepts `aspire describe --format mermaid`; `--follow` is not supported for this format.

## Security considerations

The dashboard can display sensitive information, including resource configuration, environment variables, console logs, and telemetry. Secure the dashboard and its endpoints whenever they are accessible beyond a trusted local development environment.

- Use HTTPS and require authentication for the browser frontend. The dashboard uses browser token authentication by default.
- Authenticate incoming OTLP telemetry with an API key or client certificate. Standalone mode accepts unauthenticated telemetry by default.
- Don't enable anonymous access on an untrusted network. Anyone who can reach the dashboard could view sensitive data or submit telemetry.
- Restrict OTLP endpoint access with network controls. Untrusted senders can spoof telemetry or consume CPU, memory, and network bandwidth. Telemetry storage limits reduce memory usage but aren't request rate or admission limits.

For deployment scenarios and hardening guidance, see [Aspire dashboard security considerations](https://aspire.dev/dashboard/security-considerations/).

## Configuration

The dashboard is configured when it starts up. Configuration includes frontend and OpenTelemetry Protocol (OTLP) addresses, the resource service endpoint, authentication, telemetry limits, and more.

How you configure the dashboard depends on whether it's started by the Aspire AppHost project or run in [standalone mode](https://aspire.dev/dashboard/standalone/).

To export the dashboard's own traces, set `OTEL_EXPORTER_OTLP_ENDPOINT`. Exported traces use `aspire-dashboard` as the default `service.name`. Override it with `OTEL_SERVICE_NAME` or `service.name` in `OTEL_RESOURCE_ATTRIBUTES`, using environment variables, command line arguments, or JSON configuration. `OTEL_SERVICE_NAME` takes precedence when both settings specify a service name. The dashboard does not generate a `service.instance.id`, but preserves one supplied in `OTEL_RESOURCE_ATTRIBUTES`.

### Tooltips in dashboard controls

Use `data-tooltip` for text-only tooltips instead of HTML `title` or a Fluent control's `Title` parameter.
The dashboard's shared provider displays the text using the Fluent UI tooltip component on hover or keyboard focus.
Keep accessible names such as `aria-label` separate from tooltip text. Use `FluentTooltip` only for bounded UI,
such as navigation, menus, cards, filters, and page headers. Repeated trace, log, metric, and resource items
must use the shared provider rather than creating a tooltip component per item, including for overflow badges.
Use `AspireTemplateColumn` and `AspirePropertyColumn` for grid columns so cell tooltips share the same behavior.
For select option templates, add a hidden element with `data-tooltip-option` containing the tooltip text; this preserves
the Fluent option's pointer-selection behavior.

Metrics chart points are hit-tested by Plotly rather than exposed as DOM anchors. Each chart reuses one HTML tooltip
for its points. The tooltip prefers the right side of the hovered reading and moves to the left when there isn't room.
Hovering a histogram percentile line shows its value for that interval. Percentiles with the same value share a tooltip.

### Split metrics

Switching between Graph and Table keeps the metric summary visible while the selected view loads.
The views share the **Split by** selection for gauges, sums, and histograms in Count mode. The table shows
one row per time bucket and matching tag value with a reading. Use the metric's dimension filters to narrow the
results. **Only show value updates** compares readings within the same tag value.

### Aspire AppHost

The AppHost automatically configures the dashboard, but you can override values if needed. The recommended way to configure the dashboard from the Aspire AppHost is by adding environment variables to the _launchSettings.json_ file. The `:` delimiter must be replaced with double underscore (`__`) in environment variable names. For example, `Dashboard:TelemetryLimits:MaxLogCount` is `DASHBOARD__TELEMETRYLIMITS__MAXLOGCOUNT` as an environment variable.

### Dashboard preferences

The local dashboard saves preferences as plain JSON in `$ASPIRE_HOME/dashboard/settings/<appname-hash>/settings.json`.
If `ASPIRE_HOME` is unset, it uses `~/.aspire`. Dashboard instances with the same application name share preferences
across ports and restarts. Different application names have separate files. Existing browser preferences aren't migrated.

Set `Dashboard:UI:SettingsStorage` (`DASHBOARD__UI__SETTINGSSTORAGE`) to `File` or `Browser` at startup to override the
default. The official container image defaults to `Browser` through `DOTNET_RUNNING_IN_CONTAINER=true`. Use `Browser`
on shared dashboards to keep preferences in each user's browser instead of sharing the server's settings file. Browser
storage is isolated by origin. Session state and the resource graph game's high score and sound setting stay in the
browser in both modes. In file mode, unsecured endpoint warning dismissals and text visualizer acknowledgments are
shared across browser sessions for the same application in the same Aspire profile (`ASPIRE_HOME`). The text
visualizer acknowledgment is a preference, not an access check.

### Standalone dashboard

Services that send OpenTelemetry data but aren't part of the AppHost model are telemetry sources. With an AppHost,
they're listed under **Resources** in a **Telemetry sources** section after the app's resources, and the resource type
filter can hide them. Without an AppHost, the **Telemetry sources** navigation icon opens a sidebar that lists only
telemetry sources. The standalone dashboard opens on the **Overview** of all sources: how many sources there are and the telemetry they
send, live activity, insights, and recent problems. Select a telemetry source to view its overview, with the resource
attributes it reports and a summary of its logs, traces, and metrics, or select one or more sources to view their logs,
traces, and metrics. Select **All sources** for the telemetry of every telemetry-only source. AppHost-only views and
actions, such as resource configuration, console logs, parameters, terminals, and the resource graph, are not shown.

There are many ways to provide configuration:

- Command line arguments.
- Environment variables. The `:` delimiter should be replaced with double underscore (`__`) in environment variable names.
- Optional JSON configuration file. The `ASPIRE_DASHBOARD_CONFIG_FILE_PATH` setting can be used to specify a JSON configuration file.

Example JSON configuration file:

```json
{
  "Dashboard": {
    "TelemetryLimits": {
      "MaxLogCount": 1000,
      "MaxTraceCount": 1000,
      "MaxMetricsCount": 1000
    }
  }
}
```

### Common configuration

| Option | Description |
|--------|-------------|
| `ASPNETCORE_URLS`<br/>Default: `http://localhost:18888` | One or more HTTP endpoints through which the dashboard frontend is served. When the dashboard is launched by the Aspire AppHost this address is secured with HTTPS. Securing the dashboard with HTTPS is recommended. |
| `ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL`<br/>Default: `http://localhost:18889` | The [OTLP/gRPC](https://opentelemetry.io/docs/specs/otlp/#otlpgrpc) endpoint. This endpoint hosts an OTLP service and receives telemetry using gRPC. When the dashboard is launched by the Aspire AppHost this address is secured with HTTPS. |
| `ASPIRE_DASHBOARD_OTLP_HTTP_ENDPOINT_URL`<br/>Default: `http://localhost:18890` | The [OTLP/HTTP](https://opentelemetry.io/docs/specs/otlp/#otlphttp) endpoint. This endpoint receives telemetry using Protobuf or JSON over HTTP. When the dashboard is launched by the Aspire AppHost the OTLP/HTTP endpoint isn't configured by default. |
| `ASPIRE_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS`<br/>Default: `false` | Configures the dashboard to not use authentication and accept anonymous access. This is a shortcut to configuring `Dashboard:Frontend:AuthMode`, `Dashboard:Otlp:AuthMode`, and `Dashboard:Api:AuthMode` to `Unsecured`. See [Dashboard security considerations](https://aspire.dev/dashboard/security-considerations/#anonymous-access) for the security implications. |
| `ASPIRE_DASHBOARD_CONFIG_FILE_PATH`<br/>Default: `null` | The path for an optional JSON configuration file. If the dashboard is run in a Docker container, this is the path to the configuration file in a mounted volume. |
| `ASPIRE_DASHBOARD_FILE_CONFIG_DIRECTORY`<br/>Default: `null` | The directory where the dashboard looks for key-per-file configuration. This value is optional. |
| `ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL`<br/>Default: `null` | The gRPC endpoint to which the dashboard connects for its app model data. If this value is unspecified, the resource list is populated from telemetry and console logs are unavailable. This is a shortcut to `Dashboard:ResourceServiceClient:Url`. |

Dashboard HTTP endpoints accept gzip, Brotli (`br`), deflate, and Zstandard (`zstd`) request bodies through the `Content-Encoding` header. OTLP/HTTP applies a 4 MiB limit to the decoded body and returns HTTP 413 if it is exceeded. OTLP/gRPC uses its own message compression.

### Frontend

The dashboard frontend endpoint authentication is configured with `Dashboard:Frontend:AuthMode`. The frontend can be secured with OpenID Connect (OIDC) or browser token authentication.

Browser token authentication works by asking for a token. The token can either be entered in the UI or provided as a query string value to the login page. For example, `https://localhost:1234/login?t=TheToken`. When the token is successfully authenticated, an auth cookie is persisted to the browser and the browser is redirected to the app.

| Option | Description |
|--------|-------------|
| `Dashboard:Frontend:AuthMode`<br/>Default: `BrowserToken` | Can be set to `BrowserToken`, `OpenIdConnect`, or `Unsecured`. `Unsecured` should only be used during local development. It's not recommended when hosting the dashboard publicly or in other settings. |
| `Dashboard:Frontend:BrowserToken`<br/>Default: `null` | Specifies the browser token. If it isn't specified, the dashboard generates one. Tooling that automates login can specify a token and open a browser with the token in the query string. A new token should be generated each time the dashboard is launched. |
| `Dashboard:Frontend:MaxConsoleLogCount`<br/>Default: `100,000` | The maximum number of console log messages retained in the viewer and database. The database limit is shared across resources. When the limit is exceeded, the oldest messages are removed. |
| `Dashboard:Frontend:PublicUrl`<br/>Default: `null` | Specifies the public URL used to access the dashboard frontend and construct links to it. If a public URL isn't specified, the frontend endpoint is used instead. This setting is important when the dashboard is accessed through a proxy and its endpoint isn't directly reachable. |
| `Dashboard:Frontend:DisableWebSocketCompression`<br/>Default: `false` | Disables compression for the Blazor WebSocket connection. Set to `true` when a reverse proxy, such as IIS ARR, doesn't support compressed WebSocket messages. Disabling compression increases WebSocket bandwidth usage. |
| `Dashboard:Frontend:OpenIdConnect:NameClaimType`<br/>Default: `name` | Specifies one or more claim types used to display the authenticated user's full name. Can be a single claim type or a comma-delimited list. |
| `Dashboard:Frontend:OpenIdConnect:UsernameClaimType`<br/>Default: `preferred_username` | Specifies one or more claim types used to display the authenticated user's username. Can be a single claim type or a comma-delimited list. |
| `Dashboard:Frontend:OpenIdConnect:RequiredClaimType`<br/>Default: `null` | Specifies the claim that must be present for authorized users. Authorization fails without this claim. This value is optional. |
| `Dashboard:Frontend:OpenIdConnect:RequiredClaimValue`<br/>Default: `null` | Specifies the value of the required claim. Only used if `Dashboard:Frontend:OpenIdConnect:RequiredClaimType` is also specified. This value is optional. |
| `Dashboard:Frontend:OpenIdConnect:ClaimActions`<br/>Default: `null` | An optional list of claim actions to configure on the OpenID Connect options. Each entry specifies a `ClaimType` and `JsonKey`, with optional `SubKey`, `IsUnique`, and `ValueType` properties. |
| `Authentication:Schemes:OpenIdConnect:Authority`<br/>Default: `null` | URL to the identity provider (IdP). |
| `Authentication:Schemes:OpenIdConnect:ClientId`<br/>Default: `null` | Identity of the relying party (RP). |
| `Authentication:Schemes:OpenIdConnect:ClientSecret`<br/>Default: `null` | A secret that only the real RP would know. |
| Other properties of [`OpenIdConnectOptions`](https://learn.microsoft.com/dotnet/api/microsoft.aspnetcore.authentication.openidconnect.openidconnectoptions)<br/>Default: `null` | Values inside configuration section `Authentication:Schemes:OpenIdConnect:*` are bound to `OpenIdConnectOptions`, such as `Scope`. |

Additional configuration may be required when using `OpenIdConnect` behind a reverse proxy that terminates SSL. Check whether `ASPNETCORE_FORWARDEDHEADERS_ENABLED` needs to be set to `true`. For more information, see [Configure ASP.NET Core to work with proxy servers and load balancers](https://learn.microsoft.com/aspnet/core/host-and-deploy/proxy-load-balancer).

### OTLP

The OTLP endpoint authentication is configured with `Dashboard:Otlp:AuthMode`. The endpoint can be secured with an API key or [client certificate authentication](https://learn.microsoft.com/aspnet/core/security/authentication/certauth).

API key authentication requires each OTLP request to have a valid `x-otlp-api-key` header value matching either the primary or secondary key. Client certificate authentication validates the TLS connection's client certificate using ASP.NET Core certificate authentication and, optionally, an explicit certificate allowlist.

| Option | Description |
|--------|-------------|
| `Dashboard:Otlp:AuthMode`<br/>Default: `Unsecured` | Can be set to `ApiKey`, `ClientCertificate`, or `Unsecured`. `Unsecured` should only be used during local development. It's not recommended when hosting the dashboard publicly or in other settings. |
| `Dashboard:Otlp:PrimaryApiKey`<br/>Default: `null` | Specifies the primary API key. A value with at least 128 bits of entropy is recommended. This value is required when auth mode is `ApiKey`. |
| `Dashboard:Otlp:SecondaryApiKey`<br/>Default: `null` | Specifies an optional secondary API key. If specified, the incoming `x-otlp-api-key` header can match either the primary or secondary key. |
| `Dashboard:Otlp:SuppressUnsecuredMessage`<br/>Default: `false` | Suppresses the unsecured message displayed when `Dashboard:Otlp:AuthMode` is `Unsecured`. This should only be set when an external front door proxy secures access to the endpoint. |
| `Dashboard:Otlp:AllowedCertificates`<br/>Default: `null` | Specifies a list of allowed client certificates. See [Allowed certificates](#allowed-certificates). |
| Properties of [`CertificateAuthenticationOptions`](https://learn.microsoft.com/dotnet/api/microsoft.aspnetcore.authentication.certificate.certificateauthenticationoptions)<br/>Default: `null` | Values inside configuration section `Dashboard:Otlp:CertificateAuthOptions:*` are bound to `CertificateAuthenticationOptions`, such as `AllowedCertificateTypes`. |

For more information, see [Security considerations for running the Aspire dashboard: Secure telemetry endpoint](https://aspire.dev/dashboard/security-considerations/#secure-telemetry-endpoint).

#### Allowed certificates

When using client certificate authentication, `Dashboard:Otlp:AllowedCertificates` can configure an explicit certificate allowlist. Each entry requires a `Thumbprint` containing the SHA256 thumbprint of the certificate to allow. If no allowed certificates are configured, all certificates that pass [ASP.NET Core certificate validation](https://learn.microsoft.com/aspnet/core/security/authentication/certauth#configure-certificate-validation) can authenticate.

Example JSON configuration:

```json
{
  "Dashboard": {
    "Otlp": {
      "AllowedCertificates": [
        {
          "Thumbprint": "HEX_SHA256_THUMBPRINT"
        }
      ]
    }
  }
}
```

### OTLP CORS

Cross-origin resource sharing (CORS) can be configured to allow browser apps to send telemetry to the dashboard. Use the `Dashboard:Otlp:Cors` section to configure allowed origins and headers.

| Option | Description |
|--------|-------------|
| `Dashboard:Otlp:Cors:AllowedOrigins`<br/>Default: `null` | A comma-delimited list of allowed origins. It can include the `*` wildcard to allow any domain. This value is optional. |
| `Dashboard:Otlp:Cors:AllowedHeaders`<br/>Default: `null` | A comma-delimited list of allowed headers. This value is optional. |

The dashboard only supports the `POST` method for sending telemetry and doesn't allow configuration of the allowed methods (`Access-Control-Allow-Methods`) for CORS. For more information, see [Enable browser telemetry](https://aspire.dev/dashboard/enable-browser-telemetry/).

### API

The API section configures the dashboard's Telemetry HTTP API (`/api/telemetry/*`) endpoints. The API is enabled by default and secured with API key authentication. The API key is generated automatically if one isn't provided.

| Option | Description |
|--------|-------------|
| `Dashboard:Api:Disabled`<br/>Default: `false` | Disables the Telemetry HTTP API endpoints. When `true`, the endpoints aren't registered. Set `ASPIRE_DASHBOARD_API_DISABLED=true` to disable the API with an environment variable. |
| `Dashboard:Api:Enabled`<br/>Default: `true` | **Deprecated.** Use `Dashboard:Api:Disabled` instead. When `false`, disables the Telemetry HTTP API endpoints. |
| `Dashboard:Api:AuthMode`<br/>Default: `ApiKey` | Can be set to `ApiKey` or `Unsecured`. `Unsecured` should only be used during local development. |
| `Dashboard:Api:PrimaryApiKey`<br/>Default: Auto-generated | Specifies the primary API key. A value with at least 128 bits of entropy is recommended. When auth mode is `ApiKey` and no key is provided, a 128-bit key is generated at startup. |
| `Dashboard:Api:SecondaryApiKey`<br/>Default: `null` | Specifies an optional secondary API key. |

### Resources

The dashboard connects to a resource service to load and display resource information. The client supports API key and client certificate authentication.

| Option | Description |
|--------|-------------|
| `Dashboard:ResourceServiceClient:Url`<br/>Default: `null` | The gRPC endpoint to which the dashboard connects for its data. If this value is unspecified, the dashboard shows telemetry data but no resource list or console logs. |
| `Dashboard:ResourceServiceClient:AuthMode`<br/>Default: `null` | Can be set to `ApiKey`, `Certificate`, or `Unsecured`. This value is required if a resource service URL is specified. `Unsecured` should only be used during local development. |
| `Dashboard:ResourceServiceClient:ApiKey`<br/>Default: `null` | The API key sent to the resource service in the `x-resource-service-api-key` header. This value is required when auth mode is `ApiKey`. |
| `Dashboard:ResourceServiceClient:ClientCertificate:Source`<br/>Default: `null` | Can be set to `File` or `KeyStore`. This value is required when auth mode is `Certificate`. |
| `Dashboard:ResourceServiceClient:ClientCertificate:FilePath`<br/>Default: `null` | The PKCS#12/PFX certificate file path. The file should contain the client certificate and its private key. This value is required when source is `File`. |
| `Dashboard:ResourceServiceClient:ClientCertificate:Password`<br/>Default: `null` | The optional password for the certificate file. |
| `Dashboard:ResourceServiceClient:ClientCertificate:Subject`<br/>Default: `null` | The certificate subject. This value is required when source is `KeyStore`. |
| `Dashboard:ResourceServiceClient:ClientCertificate:Store`<br/>Default: `My` | The certificate [`StoreName`](https://learn.microsoft.com/dotnet/api/system.security.cryptography.x509certificates.storename). |
| `Dashboard:ResourceServiceClient:ClientCertificate:Location`<br/>Default: `CurrentUser` | The certificate [`StoreLocation`](https://learn.microsoft.com/dotnet/api/system.security.cryptography.x509certificates.storelocation). |

File-based client certificate loading uses `X509CertificateLoader.LoadPkcs12FromFile` and accepts only PKCS#12/PFX files, with or without a password. Unlike earlier versions, it does not accept standalone DER/PEM certificates, PKCS#7 containers, Windows serialized certificates, or Authenticode-signed files. To migrate, export the client certificate and its private key as PKCS#12/PFX, or use `KeyStore` to select an installed certificate with an associated private key.

#### Telemetry limits

Telemetry is stored in memory. To avoid excessive memory usage, the dashboard limits stored telemetry. Log, trace, and metric retention limits evict the oldest stored values when full; attribute and span-event limits truncate incoming data, and the resource limit rejects telemetry for new resources after the limit is reached.

Telemetry limits have different scopes depending on the telemetry type:

- `MaxLogCount` and `MaxTraceCount` are shared across resources.
- `MaxMetricsCount` is per resource.

| Option | Description |
|--------|-------------|
| `Dashboard:TelemetryLimits:MaxLogCount`<br/>Default: `100,000` | The maximum number of log entries. The limit is shared across resources. |
| `Dashboard:TelemetryLimits:MaxTraceCount`<br/>Default: `100,000` | The maximum number of traces. The limit is shared across resources. |
| `Dashboard:TelemetryLimits:MaxMetricsCount`<br/>Default: `50,000` | The maximum number of metric data points. The limit is per dimension. |
| `Dashboard:TelemetryLimits:MaxAttributeCount`<br/>Default: `128` | The maximum number of attributes on telemetry. |
| `Dashboard:TelemetryLimits:MaxAttributeLength`<br/>Default: `null` | The maximum length of attributes. |
| `Dashboard:TelemetryLimits:MaxSpanEventCount`<br/>Default: `null` | The maximum number of events on span attributes. |
| `Dashboard:TelemetryLimits:MaxResourceCount`<br/>Default: `10,000` | The maximum number of resources tracked by the dashboard. |

### Other

| Option | Description |
|--------|-------------|
| `Dashboard:ApplicationName`<br/>Default: `Aspire` | The configured application name scopes authentication and antiforgery cookie names and dashboard data persisted on disk. It also supplies the UI display name when no resource service URL is specified; otherwise, the resource service supplies the display name. Collapsed-resource state in browser storage is scoped by that display name. Other browser preferences, such as time format, are not application-scoped and can be shared when applications use the same browser origin. Application-name scoping is not a security boundary. |
| `Dashboard:UI:DisableResourceGraph`<br/>Default: `false` | Disables the resource graph UI. |
| `Dashboard:UI:DisableImport`<br/>Default: `false` | Disables the telemetry import UI. |
| `Dashboard:UI:DisableAgentHelp`<br/>Default: `false` | Disables the **AI Agents** button in the dashboard header. When `false`, the button opens a dialog with instructions for using AI coding agents with the dashboard. |

For the maintained configuration reference, see [Aspire dashboard configuration](https://aspire.dev/dashboard/configuration/).

## Data collection

The software may collect information about you and your use of the software and send it to Microsoft. Microsoft may use this information to provide services and improve our products and services. You may turn off the telemetry as described in the repository. There are also some features in the software that may enable you and Microsoft to collect data from users of your applications. If you use these features, you must comply with applicable law, including providing appropriate notices to users of your applications together with a copy of Microsoft’s privacy statement. Our privacy statement is located at https://go.microsoft.com/fwlink/?LinkId=521839. You can learn more about data collection and use in the help documentation and our privacy statement. Your use of the software operates as your consent to these practices.

### Opting out of data collection

Aspire dashboard usage and error telemetry uses Azure Monitor directly, independently of an IDE debug session, with a dashboard-specific Application Insights destination. This reporting path includes dashboards launched by the CLI, standalone dashboards, and deployed dashboards. To opt out for all users accessing the dashboard, set the `ASPIRE_DASHBOARD_TELEMETRY_OPTOUT` environment variable to `true` (or `1`) in the AppHost or dashboard process. IDE telemetry settings do not control this direct reporting.

Startup telemetry records the startup result, duration, failure type, launch context, and configured persistence mode. Configure the context with `Dashboard:LaunchContext` or the `DASHBOARD__LAUNCHCONTEXT` environment variable. AppHost and CLI launchers set `apphost` and `cli`, respectively; container deployments can set `container`. Context values are trimmed and matched case-insensitively, and missing or unrecognized values are reported as `unknown`. Persistence mode is configured by `Dashboard:Data:PersistenceMode` or `ASPIRE_DASHBOARD_PERSISTENCE_MODE` and reported as `none`, `run`, or `resume`; invalid text and undefined values are reported as `unknown`.

All product events and operations include dashboard version/build information, `deployment.environment.name` (`ci` or `local`), `os.name`, `os.type`, `os.version`, a hashed MAC address, and a persisted device ID when available. These values use the same detection and machine-information providers as the CLI. CI detection checks known CI process environment variables without reporting their values. Microsoft-internal detection also reuses the CLI's OS/account and GitHub-membership probes and cached results. It reports `aspire.dashboard.is_microsoft_internal` and the detection source when available; detected Microsoft-internal alias and domain are included only outside CI. Credentials and raw MAC addresses are not reported. Metadata detection is skipped when dashboard telemetry is opted out.

Product log and trace providers use the OpenTelemetry resource name `aspire-dashboard`, which supplies their Azure cloud role. Diagnostic OTLP tracing also defaults to `aspire-dashboard` and retains its separate configured resource identity.

Product telemetry uses separate providers from diagnostic OTLP tracing and does not export application logs, traces, or metrics received by the dashboard. Usage and sanitized error events are Information-level structured logs in the product event category from an isolated logger factory owned by the hosted telemetry manager and configured through shared telemetry helpers. This pipeline contains only Azure Monitor product export, with no scope export. Ordinary logs are excluded by logger-factory isolation, not by product-specific category or level filters on the logger provider or batch processor. Application logging configuration cannot disable product events or enable export of ordinary logs. Product events do not reach application file/console providers, while ordinary dashboard/framework logs are retained locally. Usage and error events create no spans or activity events, and logs use only ambient trace/span correlation. Commands remain activity-based. Reporting includes the default metadata above, bounded component and command metadata, and exception types/runtime versions. Reported properties are scalar values; strings are truncated to at most 1,024 characters, and collections are excluded. Exception messages, stack traces, raw browser user agents, resource names, unknown property keys, and PII-classified properties are excluded. Handled errors and unhandled Blazor circuit errors are recorded as sanitized logs independently of trace sampling; no fallback activity is created when there is no ambient activity.

Telemetry enablement is resolved once from configuration. For backwards compatibility, the legacy AppHost-forwarded `Dashboard:DebugSession:TelemetryOptOut` setting (`DASHBOARD__DEBUGSESSION__TELEMETRYOPTOUT`) is still honored; either it or the direct opt-out setting disables reporting. The obsolete debug-session transport settings are ignored. Instrumentation is independent of provider lifecycle: a hosted telemetry manager attempts to initialize the reported providers before requests are served. Its shared telemetry provider owns both Azure Monitor signals, flushes and shuts them down concurrently, and disposes the trace provider and isolated logging services without affecting the application logger factory. Exporter or storage initialization failures are logged locally and do not prevent the dashboard from starting.

For details about the data collected and how it's used, see [Microsoft-collected dashboard telemetry](https://aspire.dev/dashboard/microsoft-collected-dashboard-telemetry/).
