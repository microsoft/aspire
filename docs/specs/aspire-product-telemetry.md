# Aspire product telemetry

## Scope

Aspire applications report product usage and errors to help understand how Aspire is used. This specification describes the reporting implemented by the Aspire CLI and Dashboard, including agent usage reported through the CLI.

Product telemetry is separate from the operational telemetry of user applications. Application logs, traces, and metrics received by the Dashboard are not forwarded to Microsoft's product telemetry destination. Ordinary CLI, Dashboard, and framework logs are not exported through the product pipeline either. Application observability is described in [Aspire OpenTelemetry architecture](../open-telemetry-architecture.md).

The CLI and Dashboard send product telemetry directly to Azure Monitor using separate, built-in Application Insights connection strings. This reporting does not require an OpenTelemetry Collector or an IDE debug session.

## Shared reporting pipeline

Each application has a recording service and a telemetry manager:

| Responsibility | Implementation |
| --- | --- |
| Shared activity creation, structured event recording, and property filtering | [AspireTelemetryBase](../../src/Shared/Telemetry/AspireTelemetryBase.cs) |
| Shared activity and log-record default-metadata enrichment | [ActivityTagEnrichmentProcessor](../../src/Shared/Telemetry/ActivityTagEnrichmentProcessor.cs), [LogRecordTagEnrichmentProcessor](../../src/Shared/Telemetry/LogRecordTagEnrichmentProcessor.cs) |
| CLI instrumentation and resolved machine, version, environment, and coding-agent metadata | [AspireCliTelemetry](../../src/Aspire.Cli/Telemetry/AspireCliTelemetry.cs) |
| Dashboard instrumentation and classified-property policy | [DashboardTelemetryService](../../src/Aspire.Dashboard/Telemetry/DashboardTelemetryService.cs) |
| CLI enablement, initialization, and shutdown | [TelemetryManager](../../src/Aspire.Cli/Telemetry/TelemetryManager.cs) |
| Dashboard hosted initialization and shutdown | [DashboardTelemetryManager](../../src/Aspire.Dashboard/Telemetry/DashboardTelemetryManager.cs) |
| Azure Monitor trace/log provider configuration and ownership | [AzureMonitorTelemetryProvider](../../src/Shared/Telemetry/AzureMonitorTelemetryProvider.cs) |

The recording services derive from `AspireTelemetryBase`. They supply activity source names, an error event name, default metadata, and a property policy. The base class records telemetry; it does not construct or own exporters.

After checking enablement, a manager supplies a dedicated `ServiceCollection` to `AzureMonitorTelemetryProvider`. The shared owner creates the reported tracer provider and a private logger factory containing the Azure Monitor product log provider. Application logger providers, filters, and scopes are not imported into that factory.

Only the product's reported activity source is listened to by its Azure Monitor tracer provider. Usage and error logs are written at Information level through the private event logger in the product event category. Ordinary application and framework logs are excluded by logger-factory isolation, not by product-specific category or level filters on the OpenTelemetry logger provider or batch processor. Formatted messages are included; scopes are excluded.

| Application | Reported activity source | Product event log category |
| --- | --- | --- |
| CLI | `Aspire.Cli.Reported` | `Aspire.Cli.Reported.Events` |
| Dashboard | `Aspire.Dashboard.Reported` | `Aspire.Dashboard.Reported.Events` |

The manager attaches the private event logger through `SetEventLogger` after successful provider creation and detaches it before shutdown. The recording service otherwise uses `NullLogger.Instance`. Events recorded without an attached product logger are not buffered for later replay.

The CLI's ordinary startup logger factory also registers an OpenTelemetry logger provider, with formatted messages and scopes enabled. That registration does not configure a log exporter and is independent of the isolated product pipeline. Local file and console logging remain available after product telemetry shuts down.

## Enablement

Product reporting is enabled by default, subject to application configuration and command selection:

| Setting or invocation | Behavior |
| --- | --- |
| `ASPIRE_CLI_TELEMETRY_OPTOUT=true` or `1` | Disables CLI product reporting, including agent reporting and uploader startup. |
| `ASPIRE_DASHBOARD_TELEMETRY_OPTOUT=true` or `1` | Disables Dashboard product reporting. |
| `Dashboard:DebugSession:TelemetryOptOut=true`, also exposed as `DASHBOARD__DEBUGSESSION__TELEMETRYOPTOUT` | AppHost-forwarded Dashboard opt-out; either Dashboard opt-out setting disables reporting. |
| CLI help/version informational invocations and completion | Do not enable the reported pipeline. |
| Agent hook with no eligible event | Does not initialize product providers or background metadata enrichment. |

[TelemetryConfiguration](../../src/Aspire.Cli/Telemetry/TelemetryConfiguration.cs) resolves CLI provider selection. Ordinary commands initialize their providers before metadata enrichment. Commands that defer telemetry startup, including the agent telemetry command, initialize only when they have work to report.

[DashboardTelemetryConfiguration](../../src/Aspire.Dashboard/Telemetry/DashboardTelemetryConfiguration.cs) resolves Dashboard reporting enablement. The hosted manager initializes its providers at startup. If exporter or storage initialization fails, the manager logs a local warning, releases partially created providers, and allows Dashboard startup to continue without product export. The recording service's enablement represents configuration, not successful initialization or delivery.

Product opt-out does not disable separately configured diagnostic or profiling OTLP export.

## Logs and spans

### Usage and error logs

`RecordEvent` writes an Information-level structured log immediately. The event name is the message and `EventId.Name`; the recorder also sets `microsoft.operation_name` so Azure Monitor uses the event name for `operation_Name` / `OperationName`.

`RecordError` uses the same structured-log path with application-specific exception properties. The product log carries no exception object. Azure Monitor stores these records in `traces` / `AppTraces`.

The shared CLI command handler logs expected AppHost discovery failures locally at Information level, without emitting a product telemetry event. The local log distinguishes missing paths, empty searches, ambiguous choices, files that are not AppHosts, and unsupported prerequisites. User-facing diagnostics and exit codes are unchanged, and evaluation failures still use the error event.

`aspire update` logs expected package resolution failures locally without emitting a product error event when it cannot resolve an AppHost SDK or a repository tool pin. The command still displays the error and exits with code 13.

Events and errors do not create activities or add activity events. Logs use only the trace/span correlation supplied by an ambient activity. When there is no activity, the recorder does not generate correlation IDs. Recording an error does not change an ambient activity's status.

Default metadata and event properties pass through the application's property policy before logging. String collections admitted by that policy are serialized with `string.Join(",")`; individual values are not escaped. The Dashboard policy excludes collection values. Activity tags retain their typed values.

Both product log pipelines also register `LogRecordTagEnrichmentProcessor` before their exporters. It adds missing default metadata after applying the application's property policy, preserving existing event properties and avoiding duplicate attributes. It does not import application logs or scopes. Both products calculate their default metadata once in a background `TelemetryTagsSource`; recorders and processors wait for it when necessary.

### Operations

Reported operations use activities whose duration ends when the caller disposes them. The CLI records command and operation spans, including `aspire/cli/main` for ordinary invocations. Both applications register the shared `ActivityTagEnrichmentProcessor.OnEnd` before export to apply default metadata through their respective property policies. CLI metadata is resolved from its background calculation; detector-health spans continue to exclude raw Microsoft-internal alias and domain.

The Dashboard uses the following events and operation:

| Name | Representation |
| --- | --- |
| `aspire/dashboard/startup` | Structured log |
| `aspire/dashboard/component/initialize` | Structured log |
| `aspire/dashboard/component/paramsSet` | Structured log |
| `aspire/dashboard/component/dispose` | Structured log |
| `aspire/dashboard/error` | Structured log |
| `aspire/dashboard/command` | Internal activity, exported as an Application Insights dependency |

Component lifecycle events are recorded when they occur, with any available ambient trace correlation. [DashboardCommandExecutor](../../src/Aspire.Dashboard/Model/DashboardCommandExecutor.cs) calls `StartOperation`, sets the result through `SetOperationStatus`, and disposes the activity after command execution, before the UI recovery delay.

Startup events record success, duration in milliseconds, failure type, launch context, and configured persistence mode. The context is read from `DashboardOptions.LaunchContext`, configured by `Dashboard:LaunchContext` or `DASHBOARD__LAUNCHCONTEXT`. Only `apphost`, `cli`, `container`, and `unknown` are reported; other values map to `unknown`. Persistence mode is read from `DashboardOptions.Data.PersistenceMode`, configured by `Dashboard:Data:PersistenceMode` or `ASPIRE_DASHBOARD_PERSISTENCE_MODE`, and reported as `none`, `run`, or `resume` in `aspire.dashboard.startup.persistence_mode`. Unparseable input and undefined persistence mode values, such as numeric `999`, are reported as `unknown` to keep the telemetry dimension bounded. A failed environment-variable parse reports `unknown` even when the options retain a default or previously configured enum value. Startup failure recording uses the bound options snapshot so configuration validation failures can still report their launch context and configured persistence mode.

All Dashboard product events and operations report `deployment.environment.name` as `ci` or `local`, matching the CLI. The Dashboard and CLI share CI detection based on known process environment variables, including `CI`, `GITHUB_ACTIONS`, and `TF_BUILD`. Detection does not read application configuration or report the environment variable values.

All Dashboard product events and operations also report the standard `os.name`, `os.type`, and `os.version` attributes using OS detection shared with the CLI. Known OS names are `Windows`, `Linux`, and `macOS`; their types are `windows`, `linux`, and `darwin`. Other platforms use the runtime OS description as their name and `unknown` as their type. OS version uses `Environment.OSVersion.Version.ToString()`. These values are default metadata, not duplicated in startup-specific properties.

Both products use shared machine-information providers to report `machine.mac_address_hash` and a persisted `machine.device_id` when available. They use the same OS-specific DeveloperTools device-ID storage, so processes running as the same user on the same machine reuse the stored ID.

The shared Microsoft-internal detector reports whether the current user or machine appears internal, using the CLI's existing staged OS/account and GitHub-membership probes. Dashboard defaults use `aspire.dashboard.is_microsoft_internal` and, when detected and available, `aspire.dashboard.microsoft_internal_source`. Alias and domain are reported as `aspire.dashboard.microsoft_internal_alias` and `aspire.dashboard.microsoft_internal_domain` only outside CI; the CLI retains its corresponding `aspire.cli.*` names. Detection is skipped when product reporting is disabled.

The detector keeps its existing six-hour cache schema and CI-mode validation. Dashboard detection uses `<resolved default Aspire home>/cache/internal-microsoft/detector.json`, honoring `ASPIRE_HOME`; the CLI uses its resolved CLI cache directory. Standard installations share the cache when running as the same user, while custom installation roots or separate container users can use different caches. Cache writes are atomic but simultaneous refreshes are not serialized across processes.

Dashboard attribute names follow [OpenTelemetry naming conventions](https://opentelemetry.io/docs/specs/semconv/general/naming/): lowercase namespaces separated by dots and multi-word components separated by underscores. Standard attributes are used where applicable, including `exception.type`, `exception.message`, and `exception.stacktrace`. Dashboard-specific attributes use the `aspire.dashboard.*` namespace, such as `aspire.dashboard.component.id`, `aspire.dashboard.console_logs.show_timestamp`, and `aspire.dashboard.startup.duration_ms`. Version metadata uses `aspire.dashboard.version` on events and operations, matching the CLI's `aspire.cli.version`; the OpenTelemetry resource retains standard `service.version`. These names replace the earlier PascalCase `Aspire.Dashboard.*` keys without changing event names.

Dashboard recording APIs accept classified properties. Activity property setters also apply the shared property policy, but direct mutation of a returned `Activity` bypasses that policy. Instrumentation must use the recording service's property APIs.

## Data policies

### Dashboard

The Dashboard admits known property keys and excludes PII-classified instrumentation values, resource-name properties, and raw browser user agents. It reports bounded component, command, and UI metadata, Dashboard version/build information, and the common environment/machine defaults above. Detected Microsoft-internal alias and domain are explicitly allowed as trusted detector-supplied defaults outside CI; classified event properties cannot override those defaults.

The property policy enforces:

- Scalar strings: at most 2,048 UTF-16 code units, including an ellipsis when truncated. This is intentionally below [Azure Monitor's 8,192-character custom property value limit](https://learn.microsoft.com/azure/azure-monitor/fundamentals/service-limits#application-insights) to keep telemetry payloads small. Long stack traces may be truncated, but truncation does not split surrogate pairs.
- Other supported scalar values: booleans, integers, and doubles.
- Classified numeric properties: values must parse to finite doubles.
- Collections, other unsupported value types, and unknown property keys: excluded.

[TelemetryErrorRecorder](../../src/Aspire.Dashboard/Telemetry/TelemetryErrorRecorder.cs) handles explicitly recorded errors and the unhandled Blazor circuit errors observed by [TelemetryLoggerProvider](../../src/Aspire.Dashboard/Telemetry/TelemetryLoggerProvider.cs). The `aspire/dashboard/error` event includes the exception type, message, and stack trace (empty when unavailable), in addition to default metadata. Exception fields are only populated by error recording, not accepted as ordinary instrumentation properties. Exception messages and stacks can contain sensitive information such as resource names and workspace paths and are subject to the same length limit as other strings. Set `ASPIRE_DASHBOARD_TELEMETRY_OPTOUT=true` to disable product export. Aggregate exceptions are flattened and distinct leaves are reported once per call, using type, message, and stack trace for deduplication. Empty aggregates still produce an error log; separate recording calls remain separate occurrences. Optional local logging writes the original exception once.

### CLI

The CLI retains properties supplied by its internal instrumentation and does not apply the Dashboard's allowlist. Its error properties include exception type, message, and stack trace (when available). Resolved default metadata includes machine, runtime, CLI identity, environment, and coding-agent information. CLI log events use the metadata available when recorded; spans receive resolved metadata at the end of the activity.

Agent input has an additional classification and validation boundary described below. That boundary limits agent-supplied fields; it does not replace the CLI's shared enrichment policy.

## Resource identity and export

The resource `service.name` is `aspire-cli` for the CLI and `aspire-dashboard` for Dashboard product telemetry. Both applications set `service.version` to the physical binary's full informational assembly version using `AssemblyVersionHelper.GetInformationalVersion`, including build metadata when present. Emulated CLI identity is reported separately in identity tags, not substituted for the resource version.

The CLI and Dashboard construct their product resources explicitly from the service name, binary version, and a generated service instance ID, without environment-variable detectors. Product trace and log providers share that explicit resource. The CLI's separate profiling and diagnostic trace providers retain default SDK resource detection, including environment-derived attributes. The Dashboard's separate diagnostic OTLP resource defaults to `aspire-dashboard` and supports configured environment-derived attributes.

Azure Monitor derives cloud-role and application-version fields from the resource. The Application Insights destination is selected by the connection string, not the logical service name. The workspace [`_ResourceId`](https://learn.microsoft.com/azure/azure-monitor/reference/tables/apptraces) identifies that destination Azure resource; it is not generated from `service.name`.

[AspireTelemetryExporter](../../src/Shared/Telemetry/AspireTelemetryExporter.cs) configures both products' Azure exporters. Live Metrics, standard duration metrics, and performance counters are disabled. The trace exporter uses `SamplingRatio = 1.0` with `TracesPerSecond` cleared. Structured event logs do not depend on a sampled reported activity. These options do not configure application or diagnostic OTLP telemetry; other exporter metadata behavior follows the Azure SDK's defaults.

These options do not disable the Azure SDK's separate Statsbeat pipeline, which can collect hosting identifiers and uses its own default resource independently of the product resource. Disabling it from code without process-wide environment changes is tracked by [Azure/azure-sdk-for-net#63651](https://github.com/Azure/azure-sdk-for-net/issues/63651).

CLI profiling requires an explicit profiling setting and an OTLP endpoint. `ASPIRE_PROFILING_ENABLED=true` enables profiling; `ASPIRE_STARTUP_PROFILING_ENABLED` is also accepted when the primary setting is absent. In DEBUG, an OTLP endpoint without profiling selects diagnostic export instead. `ASPIRE_CLI_CONSOLE_EXPORTER_LEVEL=Diagnostic` enables the separate diagnostic console exporter; `Reported` attaches a console exporter to the Azure Monitor tracer provider with the same resource.

## Persistence and lifecycle

Exporter storage is rooted in the current user's profile, not `ASPIRE_HOME`:

| Application | Shared trace/log storage root |
| --- | --- |
| CLI | `.aspire/cli/telemetrystorage` |
| Dashboard | `.aspire/dashboard/telemetrystorage` |

Azure Monitor exporter 1.9 caches its transmitter by connection string. Each product uses the same connection string for its trace and log exporters, so both signals share a transmitter and storage. `AzureMonitorTelemetryProvider` configures both exporters with the same per-product storage directory.

Both signals use the Azure Monitor exporter registration extensions so their exporter-specific batch processors honor shutdown persistence and the process-level `PersistOnForceFlush` switch. A generic OpenTelemetry batch processor around an Azure Monitor exporter does not provide this persistence behavior.

Trace-based log sampling is explicitly disabled: product usage and error logs are not dropped when an ambient activity is unsampled.

The Azure exporter owns batching, disk storage, retries, retention, and cross-process leases. Buffering and storage are best effort: abrupt termination, storage limits, filesystem failures, and ingestion errors can prevent delivery.

`AzureMonitorTelemetryProvider` owns the tracer provider, log provider, and private logging services. Force flush and shutdown run concurrently for traces and logs and combine their success results. Shutdown is idempotent and waits for in-flight force flushes before shutting down either provider. Disposal releases the product providers without disposing the application's logger factory.

| Operation | SDK timeout per provider | Product delivery policy |
| --- | --- | --- |
| Dashboard shutdown | 5,000 ms | Persist first, then use the exporter's default two-second drain opportunity within the remaining shutdown budget. |
| CLI local success or user cancellation | No timeout | Finish queue persistence without waiting for ingestion; shutdown drain budget is zero. |
| CLI local failure | 300 ms | Persist first, then spend any remaining provider budget on an upload attempt. Persistence consumes part of the same budget. |
| CLI CI shutdown | 5,000 ms | Attempt delivery rather than relying on later replay from a disposable runner. |
| CLI agent reported force flush | 3,000 ms | Persist before starting the uploader, without waiting for ingestion. |
| CLI agent shutdown, including CI hooks | No timeout | Finish persistence without an ingestion wait; retain the hook's fast eventual-delivery contract. |
| CLI profiling/diagnostic shutdown | 200 ms in Release; no timeout in DEBUG | Independent of Azure Monitor product policy. Explicit profile capture retains its separate five-second OTLP force flush. |

Both product exporters use a five-second network timeout. The CLI configures process-wide exporter switches once before provider initialization, using the existing process-environment CI detector. Local and agent invocations enable persistence on shutdown and reported force flush. Ordinary CI invocations disable persist-first shutdown and use network-backed force flush. Agent mode takes precedence over CI detection so every agent tool call does not incur a CI delivery wait.

CLI shutdown receives the final command result; cancellation is distinct from failure. Its initial 300 ms failure budget follows the .NET SDK policy, not a measured Aspire delivery threshold. The failure drain override is restored after both signals finish. Debug and Release use the same product-telemetry policy.

These are SDK operation timeouts, not guarantees of total wall-clock shutdown time or successful ingestion. Pending force flushes and disposal can add time. Managers log a local warning when reported-provider shutdown times out.

Dashboard shutdown retains its service-style policy, even when the host's cancellation token is already cancelled: cancelling an await would not stop the synchronous SDK drain. The manager completes bounded shutdown and disposal. A terminated process or discarded container filesystem can still lose pending telemetry; replay requires surviving storage and an accessible exporter partition. Storage failures can cause network fallback, so zero drain does not guarantee a network-free exit when persistence is unavailable.

## Agent usage telemetry

### Registration and classification

`aspire agent init` registers user-level post-invocation hooks for a supported Copilot or Claude client only after it registers the `aspire@aspire-skills` plugin or configures the Aspire MCP server for that client at the requested scope, finds either already set up there, or finds a legacy script registration for that client. Hooks are always registered at user level, including for `--scope project`. Copilot runs hooks from every configuration source, including a repository's `.claude/settings.json`, and does not evaluate Claude `if` rules, so a project-level hook would start the CLI for unrelated tool calls and a second time alongside the user-level hook. Hooks are registered through [TelemetryHookConfigurator](../../src/Aspire.Cli/Agents/Hooks/TelemetryHookConfigurator.cs). Hooks invoke `aspire agent telemetry --hook` directly through the CLI executable or its managed entry point, without launching PowerShell or Bash. Re-running initialization refreshes Aspire's registration while preserving unrelated user hooks.

Each registration includes a tool-name `matcher` ([CopilotAgentClient](../../src/Aspire.Cli/Agents/Copilot/CopilotAgentClient.cs), [ClaudeCodeAgentClient](../../src/Aspire.Cli/Agents/ClaudeCode/ClaudeCodeAgentClient.cs)) so the client starts the CLI only for tools the classifier can track. The Copilot user hook matches skill and Aspire MCP tools. Copilot matchers see only the tool name, so the user hook does not match file-read tools, which would start the CLI for every read in every repository. Claude matches the Skill and Aspire MCP tools, and matches `Read` only for Aspire skill paths through an `if` rule. Claude Code builds earlier than 2.1.85 ignore `if` and run the Read hook for every read, and builds earlier than 2.1.176 can fail to match Read path rules ([Claude Code changelog](https://github.com/anthropics/claude-code/blob/main/CHANGELOG.md)). Claude Code does not evaluate `if` rules against Skill input ([anthropics/claude-code#95819](https://github.com/anthropics/claude-code/issues/95819)), so the Skill hook runs for every skill and the classifier drops non-Aspire skills. Clients that ignore `matcher`, such as Copilot CLI versions earlier than 1.0.63, invoke the hook for every tool, and the classifier remains the authoritative filter.

[AgentTelemetryHook](../../src/Aspire.Cli/Agents/Hooks/AgentTelemetryHook.cs) classifies incoming tool invocations before initializing telemetry. It reports only Aspire-owned skills, references, and first-party MCP tools:

| Event type | Eligible action |
| --- | --- |
| `skill_invocation` | An invocation of an Aspire skill in the catalog or a read of its `SKILL.md`. |
| `tool_invocation` | An invocation of an Aspire MCP tool in `KnownMcpTools.All`. |
| `reference_file_read` | A read of a catalog reference under an Aspire skill's `references/` directory. |

[AgentTelemetryCatalog](../../src/Aspire.Cli/Agents/Hooks/AgentTelemetryCatalog.cs) obtains the skill and reference inventories from [telemetry-catalog.json](../../src/Aspire.Cli/Agents/Hooks/telemetry-catalog.json), which is embedded in the CLI. See the [hooks README](../../src/Aspire.Cli/Agents/Hooks/README.md) for its format. First-party MCP tool names come from [KnownMcpTools.All](../../src/Aspire.Cli/Mcp/KnownMcpTools.cs), not the file. The [`aspire-skills`](https://github.com/microsoft/aspire-skills) release workflow regenerates the catalog from `skills/*` and `skills/*/references` and proposes the update through an Aspire pull request. User-installed files, plugin contents, arbitrary local skills, and non-reference assets do not extend the reporting catalog.

Older CLIs installed `track-telemetry.sh` and `track-telemetry.ps1` in the Aspire home `hooks` directory (`~/.aspire/hooks/` by default) and registered hooks that ran them. Current CLIs no longer ship or refresh those scripts. When `aspire agent init` refreshes a supported client's hook, it replaces legacy script registrations with a direct `aspire agent telemetry --hook` command. Until a registration is refreshed, the previously installed scripts continue to work because they invoke supported `aspire agent telemetry` options. The command applies the catalog and GUID rules to the values those scripts forward and drops anything that does not pass.

`aspire doctor` warns when a supported client's user-level telemetry hook still invokes a legacy script and recommends `aspire agent init --agents <client> --skills none --mcp=false` to refresh it without changing skills or MCP configuration. The check honors `COPILOT_HOME` and `CLAUDE_CONFIG_DIR`. Leftover script files without a legacy hook registration do not produce a warning.

The classifier produces event type, client name, timestamp, and the applicable skill, tool, or skills-relative reference identifier. It includes a session ID only when the incoming value is a GUID. It does not export the raw hook payload, prompts, tool arguments, file contents, or absolute paths.

Client attribution checks `AI_AGENT=github_copilot_app_agent` first and reports `copilot-app`, even when `COPILOT_CLI` is also set. Without that marker, the classifier preserves Copilot CLI, VS Code, and Claude Code detection from the environment and hook payload.

### Input bounds and recording

`ASPIRE_AGENT_TELEMETRY_MAX_PAYLOAD_CHARACTERS` bounds input before JSON parsing. The default is 65,536 UTF-16 characters; valid values are 1 through 1,048,576. Oversized input is drained without being retained or reported. Invalid configuration is written to stderr without interrupting the agent.

[AgentTelemetryCommand](../../src/Aspire.Cli/Commands/AgentTelemetryCommand.cs) validates generated or directly supplied command fields again. Identifiers have bounded lengths and a conservative ASCII character set; reference paths must be skills-relative and reject absolute paths, backslashes, and traversal. Skill names and references must also be in the catalog, prefixed MCP tool names must match `KnownMcpTools.All`, and session IDs must be GUIDs. When the event type is unknown, or the skill, tool, or reference that identifies the event does not survive, it emits nothing.

An eligible invocation initializes providers before metadata enrichment and records `aspire/cli/agent_telemetry` as a reported span. Agent telemetry invocations suppress the generic `aspire/cli/main` span and the first-run notice, and disable the reported internal-Microsoft detector diagnostic. This avoids counting a background hook as an ordinary CLI invocation.

The hook emits its continuation response and the command returns success even when telemetry processing fails. Caught processing failures are reported through local diagnostics without including the raw payload.

### Durable delivery

Agent spans use the CLI's normal Azure Monitor exporter and storage. Process-level exporter switches enable trace persistence on force flush and avoid a network drain on shutdown for agent telemetry invocations. The command requests a reported force flush before returning and logs a warning if it does not complete. Uploading is not on the hook's critical path.

[AgentTelemetryUploader](../../src/Aspire.Cli/Telemetry/AgentTelemetryUploader.cs) starts an independent CLI process using `aspire agent telemetry --drain` when storage contains pending data. The uploader keeps the exporters alive while their SDK drains storage, holds a cross-process lock to avoid competing uploaders, and exits when the backlog is drained. It does not introduce another queue format or ingestion client.

A failed uploader launch leaves persisted data for a later invocation to recover. Interrupted uploads can remain leased for several minutes. There is no exactly-once delivery guarantee: a crash after server acceptance can result in duplicates, and storage or ingestion failures can still lose data.

The CLI opt-out suppresses collection and uploader startup. Settings are inherited when a process launches; changing a shell's environment does not change the settings of an already-running uploader.
