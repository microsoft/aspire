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

The dashboard runs with its normal security: the script opens the login link that `aspire start` returns, as a user would. It fails if the dashboard renders in a language other than the one requested, so an unsupported language can't produce mislabeled screenshots. If you press Ctrl+C, it stops the AppHost it started before exiting.

## CLI

`capture/capture-cli.sh` records the CLI in a real terminal with [Hex1b](../../.agents/skills/hex1b/SKILL.md), the same terminal automation the CLI end-to-end tests use. For each locale (`en-US`, `es-ES`, and `pl-PL` by default) it saves an asciinema recording (`<locale>.cast`) plus a PNG and a text capture of each step:

1. `aspire update` with no AppHost, which shows the first-run banner and telemetry notice and asks whether to update the CLI instead
2. Declining that prompt
3. `aspire --help`
4. `aspire update --help`
5. `aspire init`, cancelled at its first prompt, which shows the update notice

Each locale runs its own copy of the CLI with `env -i`, an isolated `HOME`, and `LANG`/`LC_ALL` set to the locale, so personal configuration, tokens, and logs stay out of the recordings. The HTTP proxy points at a closed local port, so any request that would leave the machine fails instead. The help steps run in a 120-row terminal so the screenshots show the whole help, including `Usage:`.

The copy has no install sidecar and sits outside any .NET tool or npm layout, so it behaves like a CLI installed from an archive: `aspire update` offers to update the CLI itself, and the notice says to run `aspire update`. `--cli` picks the binary, not the install route. Users who installed the CLI as a .NET tool or from npm see a different update prompt and command.

```bash
./dotnet.sh build src/Aspire.Cli/Aspire.Cli.csproj /p:SkipNativeBuild=true
./playground/LocalizationCaptures/capture/capture-cli.sh
./dotnet.sh hex1b capture recording playback --file artifacts/localization-captures/cli/pl-PL.cast
```

The update check that step 5 relies on runs in the background and keeps its result in memory, so the script can't tell when it's done. It leaves `aspire init` waiting for 10 seconds before cancelling. If any locale's notice is missing, the run records every locale and then fails, naming the ones without a notice. That means either the notice failed to render in that language, or the check didn't finish. If English is missing too, it's the timing: pass a longer `--update-check-wait <seconds>`. Use `--locales`, `--cli`, and `--output` to change what's captured.

Both scripts delete the previous run's screenshots, text captures, and recordings from the output directory before they start.

## Where the strings come from

This is what `main` showed in December 2026, after [#23194](https://github.com/microsoft/aspire/pull/23194) fixed the Spanish and Polish update notice.

### Dashboard resource menu

| What users see | Source |
|---|---|
| Export .env, View JSON | `src/Aspire.Dashboard/Resources/ControlsStrings.resx`: `ExportEnv`, `ViewJson` |
| Stop, Restart, Rebuild and their tooltips | `src/Aspire.Hosting/Resources/CommandStrings.resx`: `StopName`, `RestartName`, `RebuildName`, `StopDescription`, `RestartProjectDescription`, `RebuildDescription`. Start (`StartName`, `StartDescription`) is hidden while the worker runs, so it isn't captured. Resolved in the AppHost process, so they follow the AppHost culture, not the dashboard language ([#22441](https://github.com/microsoft/aspire/issues/22441)). |
| Reset cache and its tooltip | `apphost.cs` (`WithCommand` display name and `Description`) |
| Running, Project | Hosting's invariant state and resource type values. Never translated. |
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
| Which language would you like to use? | `src/Aspire.Cli/Resources/InteractionServiceStrings.resx`: `SelectAppHostLanguage` |
| (Type to search) | Spectre.Console selection prompt default. Not localized. |
| The operation was canceled. | `src/Aspire.Cli/Resources/InteractionServiceStrings.resx`: `OperationCancelled` |
| Update notice | `src/Aspire.Cli/Resources/InteractionServiceStrings.resx`: `NewCliVersionAvailable`, `ToUpdateRunCommand`, `MoreInfoNewCliVersion`. The colors are applied in `ConsoleInteractionService.DisplayVersionUpdateNotification`, outside the translated text. Before [#23194](https://github.com/microsoft/aspire/pull/23194), the Spanish and Polish translations translated the markup tags (`[amarillo]`, `[żółty]`), so the notice silently didn't appear. |

## Limitations

- The scripts don't run on Windows. `LANG` and `LC_ALL` don't set the .NET process culture there, so the AppHost culture and CLI locale can't be controlled the same way.
- Setup uses the network: the repository restore, the Hex1b tool restore, the browser download, and the AppHost build. Only the captures themselves run offline.
- No CI job runs the harness. Run it by hand after a localization fix and compare the outputs.
- The update notice step waits a fixed time for the background update check (see [CLI](#cli)).
- The CLI captures show the archive install route only, not the .NET tool or npm routes.
- Starting the dashboard AppHost stops any other instance running from the same path, so don't run two dashboard captures, or a capture and a manual run of this playground, at once.
- The dashboard and CLI captures cover the Resources action menu, a confirmation dialog, and the `aspire update` and help flows. Other screens aren't captured.
