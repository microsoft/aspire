# Localization captures

This playground captures translated dashboard and CLI screens so we can see what users see and where each string comes from. Rerun it after a localization fix to compare against these baselines.

The scripts run on macOS and Linux. They use the network only for setup: the repository restore, the Hex1b tool restore, the one-time browser download, and building the AppHost the same way any playground run does. The dashboard captures run a small AppHost on loopback with CLI and dashboard telemetry turned off. The CLI captures use a local NuGet feed with a fake `Aspire.Cli` 99.0.0 package and run with outbound HTTP blocked.

Outputs go to `artifacts/localization-captures/`, which isn't committed.

## Dashboard

`capture/capture-dashboard.cs` starts `apphost.cs` with the source CLI, opens the Resources page in headless Chromium, and saves two screenshots per combination:

- `*_menu.png`: the `worker` resource's action menu
- `*_confirmation.png`: the confirmation dialog for the AppHost's `Reset cache` command (the script cancels it)

It also writes `strings.json` with every menu item, tooltip, and confirmation string it saw.

By default it captures:

- AppHost culture `en-US` with dashboard languages `en`, `pl`, `es`, `de`, and `ja`
- AppHost culture `pl-PL` with an English dashboard, which reproduces [#22441](https://github.com/microsoft/aspire/issues/22441)
- Widths 1280 and 768

```bash
./restore.sh
./dotnet.sh build src/Aspire.Cli/Aspire.Cli.csproj /p:SkipNativeBuild=true
./dotnet.sh run playground/LocalizationCaptures/capture/capture-dashboard.cs -- --install-browser
./dotnet.sh run playground/LocalizationCaptures/capture/capture-dashboard.cs -- \
  --cli "$(ls -d artifacts/bin/Aspire.Cli/Debug/*/aspire | head -n 1)"
```

Without `--cli`, the script uses `run-aspire.sh`, which rebuilds the CLI on every start and stop. The script stops only the AppHost instance it started, but starting this AppHost stops any other instance running from the same path, so don't run it while another capture or a manual run of this playground is going. Use `--languages`, `--widths`, `--apphost-cultures`, and `--output` to change what's captured.

The dashboard language is set explicitly with the `.AspNetCore.Culture` cookie, the same cookie the Settings dialog writes, so the machine's browser language doesn't matter. The AppHost culture is set with `LANG` and `LC_ALL`. `ASPIRE_LOCALE_OVERRIDE` doesn't work for this case: Hosting applies it in `StartAsync`, after the built-in commands and their labels have been created.

## CLI

`capture/capture-cli.sh` records the CLI in a real terminal with [Hex1b](../../.agents/skills/hex1b/SKILL.md), the same terminal automation the CLI end-to-end tests use. For each locale (`en-US`, `es-ES`, and `pl-PL` by default) it saves an asciinema recording (`<locale>.cast`) plus a PNG and a text capture of each step:

1. `aspire update` with no AppHost, which shows the first-run banner and telemetry notice and asks whether to update the CLI instead
2. Declining that prompt
3. `aspire --help`
4. `aspire update --help`
5. `aspire init`, cancelled at its first prompt, which shows the update notice

Each locale runs its own copy of the CLI with `env -i`, an isolated `HOME`, and `LANG`/`LC_ALL` set to the locale, so personal configuration, tokens, and logs stay out of the recordings. The HTTP proxy points at a closed local port, so any request that would leave the machine fails instead.

```bash
./dotnet.sh build src/Aspire.Cli/Aspire.Cli.csproj /p:SkipNativeBuild=true
./playground/LocalizationCaptures/capture/capture-cli.sh
./dotnet.sh hex1b capture recording playback --file artifacts/localization-captures/cli/pl-PL.cast
```

The update check that step 5 relies on runs in the background and keeps its result in memory, so the script can't tell when it's done. It leaves `aspire init` waiting for 10 seconds before cancelling. English is the control: if its notice is missing, the run fails. On a slow machine, pass a longer `--update-check-wait <seconds>`. Use `--locales`, `--cli`, and `--output` to change what's captured.

## Where the strings come from

This is what `main` showed when the captures were added.

### Dashboard resource menu

| What users see | Source |
|---|---|
| Export .env, View JSON | `src/Aspire.Dashboard/Resources/ControlsStrings.resx`: `ExportEnv`, `ViewJson` |
| Start, Stop, Restart, Rebuild and their tooltips | `src/Aspire.Hosting/Resources/CommandStrings.resx`: `StartName`, `StopName`, `RestartName`, `RebuildName`, `StopDescription`, `RestartProjectDescription`, `RebuildDescription`. Resolved in the AppHost process, so they follow the AppHost culture, not the dashboard language ([#22441](https://github.com/microsoft/aspire/issues/22441)). |
| Reset cache and its tooltip | `apphost.cs` (`WithCommand` display name and `Description`) |
| Running, Project | Hosting's invariant state and resource type values. Never translated. |
| Endpoint is unsecured banner | `src/Aspire.Dashboard/Resources/Layout.resx`: `MessageUnsecuredEndpointTitle` and related keys |
| All resources | `src/Aspire.Dashboard/Resources/Layout.resx`: `ResourceHeaderAllResources` |

### Dashboard confirmation dialog

| What users see | Source |
|---|---|
| Confirmation, Yes, No | Fluent UI Blazor defaults for `IDialogService.ShowConfirmationAsync`, called from `src/Aspire.Dashboard/Model/DashboardCommandExecutor.cs`. Not localized, so they stay English in every dashboard language. |
| Reset the worker cache? Cached data will be lost. | `apphost.cs` (`CommandOptions.ConfirmationMessage`) |

### CLI

| What users see | Source |
|---|---|
| Root help headings and command groups (`Usage:`, `Options:`, `Monitoring:`, ...) | `src/Aspire.Cli/Resources/HelpGroupStrings.resx`: `Usage`, `Options`, `Monitoring`, `Deployment`, `ToolsAndConfiguration`, and so on |
| `update --help` headings (`Description:`, `Usage:`, `Options:`) | System.CommandLine's own resources. `Description:` stays English in Polish. |
| Banner version line | `src/Aspire.Cli/Resources/RootCommandStrings.resx`: `BannerVersionFormat` |
| Telemetry notice | `src/Aspire.Cli/Resources/RootCommandStrings.resx`: `FirstTimeUseTelemetryNotice` |
| `update` description and options | `src/Aspire.Cli/Resources/UpdateCommandStrings.resx`: `Description`, `SelfOptionDescription`, `ChannelOptionDescription`, and so on. `ChannelOptionDescription` translates the channel names (`estable, diario`, `stabilny, dzienny`) even though `--channel` only accepts `stable` and `daily`. |
| Global options (`--log-level`, `--non-interactive`, `--nologo`, ...) | `src/Aspire.Cli/Resources/RootCommandStrings.resx`: `DebugLevelArgumentDescription`, `NonInteractiveArgumentDescription`, and so on. `DebugLevelArgumentDescription` translates the level names while the accepted values stay English. These follow the OS culture even when `ASPIRE_LOCALE_OVERRIDE` is set. |
| No Aspire AppHost project found. Would you like to update the Aspire CLI instead? | `src/Aspire.Cli/Resources/UpdateCommandStrings.resx`: `NoAppHostFoundUpdateCliPrompt` |
| [y/N] | Literal `y`/`N` keys in `ConsoleInteractionService.PromptConfirmAsync` (`src/Aspire.Cli/Interaction/ConsoleInteractionService.cs`). Not localized. |
| The --apphost option was not specified and no AppHost project files were detected. | `src/Aspire.Cli/Resources/InteractionServiceStrings.resx`: `ProjectOptionNotSpecifiedNoAppHostsFound` |
| See logs at ... | `src/Aspire.Cli/Resources/InteractionServiceStrings.resx`: `SeeLogsAt` |
| Select AppHost Language block | Hard-coded Markdown in `src/Aspire.Cli/Projects/LanguageService.cs` |
| Which language would you like to use? | `src/Aspire.Cli/Resources/InteractionServiceStrings.resx`: `SelectAppHostLanguage`. Still `state="new"` (English) in the Spanish and Polish XLF files. |
| (Type to search) | Spectre.Console selection prompt default. Not localized. |
| The operation was canceled. | `src/Aspire.Cli/Resources/InteractionServiceStrings.resx`: `OperationCancelled` |
| Update notice | `src/Aspire.Cli/Resources/InteractionServiceStrings.resx`: `NewCliVersionAvailable`, `ToUpdateRunCommand`, `MoreInfoNewCliVersion`. In Spanish and Polish the translations also translate the Spectre markup tags (`[amarillo]`, `[żółty]`, `[przygaszone]`), so rendering throws and `BaseCommand` swallows the error: the notice silently doesn't appear. |

## Limitations

- The scripts don't run on Windows. `LANG` and `LC_ALL` don't set the .NET process culture there, so the AppHost culture and CLI locale can't be controlled the same way.
- Setup uses the network: the repository restore, the Hex1b tool restore, the browser download, and the AppHost build. Only the captures themselves run offline.
- No CI job runs the harness. Run it by hand after a localization fix and compare the outputs.
- The update notice step waits a fixed time for the background update check (see [CLI](#cli)).
- The dashboard and CLI captures cover the Resources action menu, a confirmation dialog, and the `aspire update` and help flows. Other screens aren't captured.
