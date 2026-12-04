# Telemetry hooks

The Aspire CLI owns telemetry classification and delivery. Agent clients
registered by `aspire agent init` invoke `aspire agent telemetry --hook`
directly. Plugins provide skills and references; they do not register
telemetry hooks.

`aspire doctor` warns about user-level hooks that still invoke legacy telemetry
scripts and recommends
`aspire agent init --agents <client> --skills none --mcp=false` to refresh them
without changing skills or MCP configuration.

For Copilot, the refresh preserves unrelated hooks and settings in
`aspire-telemetry.json` and leaves malformed or unexpected configuration unchanged.
Scripts from a previous Aspire home can also be recognized by their ownership marker
when the script is still present.

The skills and references that may be reported are listed in
[`telemetry-catalog.json`](telemetry-catalog.json), which is embedded in the
CLI and read by `AgentTelemetryCatalog`:

```json
{
  "skills": [ "aspire", "aspire-init" ],
  "references": [ "aspire-init/references/templates.md" ]
}
```

Each property is required exactly once and must be a non-empty, ordinally
sorted array of unique strings. References are skill-relative paths under a
listed skill's `references/` directory. Both the hook classifier and
`aspire agent telemetry` check values against the catalog, so legacy hook
scripts installed by older CLIs cannot report unlisted values.
`AgentTelemetryCatalogTests` validate parsing, and `AgentTelemetryHookTests`
exercise the embedded catalog.

First-party MCP tool names come from the CLI's
[`KnownMcpTools.All`](../../Mcp/KnownMcpTools.cs), not the catalog file.
The [aspire-skills](https://github.com/microsoft/aspire-skills) release workflow
regenerates this file from `skills/*` and `skills/*/references` and proposes
the update through an Aspire pull request.

See [Agent usage telemetry](../../../../docs/specs/aspire-product-telemetry.md#agent-usage-telemetry)
for registration, legacy hook handling, classification, privacy, and delivery
behavior.
