# Set up your machine to contribute

These instructions will get you ready to contribute to this project. If you just want to use Aspire, see [using-latest-daily.md](/docs/using-latest-daily.md).

## Contents

- [Getting set up](#getting-set-up)
  - [Prepare the machine](#prepare-the-machine)
  - [Using the `dotnet` CLI](#using-the-dotnet-cli)
  - [Build the repo](#build-the-repo)
- [Verify your setup](#verify-your-setup)
  - [Run TestShop](#run-testshop)
  - [View Dashboard](#view-dashboard)
- [Testing](#testing)
  - [Running tests](#running-tests)
  - [Playwright browser tests](#playwright-browser-tests)
  - [Quarantined and outerloop tests](#quarantined-and-outerloop-tests)
  - [Testing pull request changes](#testing-pull-request-changes)
- [Coding Agents](#coding-agents)
  - [`code-review`](#code-review)
  - [`pr-testing`](#pr-testing)
  - [`cli-e2e-testing`](#cli-e2e-testing)
  - [`ci-test-failures`](#ci-test-failures)
- [Development environments](#development-environments)
  - [Using VS Code](#using-vs-code)
  - [Using Visual Studio](#using-visual-studio)
- [Area-specific guidance](#area-specific-guidance)
  - [Localization](#localization)
  - [Integrations](#integrations)
  - [Native build](#native-build)
  - [Building the VS Code extension](#building-the-vs-code-extension)
- [Trying your changes locally](#trying-your-changes-locally)
  - [Running the Aspire CLI from source](#running-the-aspire-cli-from-source)
  - [Generating local NuGet packages](#generating-local-nuget-packages)
  - [Creating a local Aspire build with `localhive`](#creating-a-local-aspire-build-with-localhive)
- [Tips and known issues](#tips-and-known-issues)
  - [Package validation](#package-validation)

## Getting set up

### Prepare the machine

See [machine-requirements.md](/docs/machine-requirements.md).

### Using the `dotnet` CLI

After restore, `dotnet` commands run from this repo use the repo-local SDK because `global.json` includes `.dotnet` in the SDK search path. Use `./dotnet.sh` on Unix or `.\dotnet.cmd` on Windows when you need to force the repo-local SDK explicitly.

### Build the repo

First run `./restore.sh` (macOS and Linux) or `.\restore.cmd` (Windows) to install the repo-local .NET SDK. Then build with `./build.sh` (macOS and Linux) or `.\build.cmd` (Windows).

The repository uses the .NET 11 SDK pinned in `global.json` and .NET 10/11 runtimes. The default library target is `net10.0`; multitargeted libraries also target `net11.0`. The CLI targets `net11.0`. .NET 8/9 SDKs and runtimes are not needed for local builds or tests. MSBuild tasks retain a `net472` target for Visual Studio, and compiler-hosted analyzers retain `netstandard2.0`.

Builds treat warnings as errors, except for the repository-wide `WarningsNotAsErrors` policy. The build entry points evaluate `eng/WarningPolicy.proj`, which imports `Directory.Build.props`, with the build's configuration and MSBuild property arguments. They forward the resulting exemptions through Arcade's `-warnNotAsError` option so they also apply to its standalone NuGet restore. Additional exemptions supplied with that option are merged with the evaluated policy; warning codes do not need to be duplicated in the scripts. Cleanup (`-clean`) skips this evaluation and does not require installing the SDK.

NuGet auditing uses `https://data.nuget.org/v3/index.json` for vulnerability metadata, independently of the package download feeds. Vulnerability findings remain visible as warnings by default. Pass `/p:TreatNuGetAuditWarningsAsErrors=true` to make them errors instead. Arcade disables auditing for official builds; this behavior is unchanged. These exemptions do not remediate vulnerable dependencies.

## Verify your setup

### Run TestShop

This will confirm that you're all set up.

In your shell or in VS Code:

```shell
dotnet restore playground/TestShop/TestShop.AppHost/TestShop.AppHost.csproj
dotnet run --project playground/TestShop/TestShop.AppHost/TestShop.AppHost.csproj
```

`dotnet run` delegates to `aspire run` for local orchestration. To publish deployment
artifacts, use `aspire publish` instead of passing `--operation publish` to `dotnet run`.

Or, if you are using Visual Studio:

1. Open `Aspire.slnx`
2. Set the Startup Project to be the `AppHost` project (it's under `\playground\TestShop`). Make sure the launch profile is set to "http".
3. <kbd>F5</kbd> to debug, or <kbd>Ctrl+F5</kbd> to launch without debugging.

### View Dashboard

When you start the sample app in Visual Studio, it will automatically open your browser to show the dashboard.

Otherwise if you are using the command line, when you have the Aspire app running, open the dashboard URL in your browser. The URL is shown in the app's console output like this: `Now listening on: http://localhost:15888`. You can change the default URL in the launchSettings.json file in the AppHost project.

## Testing

### Running tests

To run tests, use the build script:

```bash
./build.sh --test  # Linux/macOS
.\build.cmd --test # Windows
```

### Playwright browser tests

Local builds do not install Playwright browsers automatically, including on Windows.
The Playwright NuGet package is still restored and the test projects are still
compiled, but browser-based tests require the matching browser binaries to be
installed before they can run on a clean machine.

Opt in when building the relevant test project, for example:

```powershell
.\build.cmd -build -projects tests\Aspire.Dashboard.Playwright.Tests\Aspire.Dashboard.Playwright.Tests.csproj /p:InstallBrowsersForPlaywright=true
```

```bash
./build.sh --build --projects tests/Aspire.Dashboard.Playwright.Tests/Aspire.Dashboard.Playwright.Tests.csproj /p:InstallBrowsersForPlaywright=true
```

Use the same property for the other Playwright-based test projects. Browsers are
installed under `artifacts/bin/playwright-deps`; repeat the opt-in build after
removing that directory or updating Playwright. Running tests with `--no-build`
does not perform this setup. CI and Codespaces retain their existing browser
provisioning behavior, and `InstallBrowsersForPlaywright=false` still explicitly
disables it.

### Quarantined and outerloop tests

Flaky tests may be marked as quarantined to prevent them from blocking CI while being investigated and fixed. See [quarantined-tests.md](/docs/quarantined-tests.md) for more information on working with quarantined tests.

Long-running or resource-intensive tests may be marked as outerloop. See [outerloop-tests.md](/docs/outerloop-tests.md) for more information.

When running tests locally or in automated environments, use the test filters to exclude known flaky and outerloop tests:

```bash
dotnet test --no-launch-profile -- \
  --filter-not-trait "quarantined=true" \
  --filter-not-trait "outerloop=true"
```

### Testing pull request changes

To test changes from a specific pull request locally, see [dogfooding-pull-requests.md](/docs/dogfooding-pull-requests.md) for instructions on installing Aspire CLI and NuGet packages built by that PR's CI run.

To validate how the CLI resolves `Aspire.*` packages for **staging** and **stable** release-branch builds (including making an installed PR build behave like a staging build), see [cli-staging-validation.md](/docs/cli-staging-validation.md).

The Go CLI E2E scenarios in `GoCodegenValidationTests` cover interactive initialization,
non-interactive initialization in an empty directory and alongside an existing Go application,
SDK refresh, and Go build/vet checks. `GoStarterTemplateTests.RestoreAndBuildGoStarterFromStablePackages`
requires a stable-shaped local hive; normal prerelease PR archives skip that test.

**Prerequisite:** use an already-built stable-shaped local-hive archive containing the CLI
and matching packages at an unpublished stable version. Building one with
`localhive --version 17.0.99 --archive` currently fails during packing with `NU5104`
because stable component packages depend on prerelease .NET 11 packages. This also
affects Linux; changing the RID does not avoid the package-version restriction.
The test command below does not prepare that archive or validate a stable native bundle.

Given such an archive, exercise both classes on Linux with Docker:

```bash
ASPIRE_E2E_ARCHIVE="/path/to/stable-shaped-localhive.tar.gz" \
  dotnet test --project tests/Aspire.Cli.EndToEnd.Tests/Aspire.Cli.EndToEnd.Tests.csproj --no-launch-profile -- \
    --filter-class "*.GoCodegenValidationTests" --filter-class "*.GoStarterTemplateTests" \
    --filter-not-trait "quarantined=true" --filter-not-trait "outerloop=true"
```

Use an unpublished stable version for the local hive. The stable starter test runs the CLI
with a stable identity, an isolated NuGet cache and the hive as its package source. It checks
the exact Go and Redis package pins, regenerates the SDK and compiles/vets it. The separate
`CreateAndRunGoStarterProject` scenario verifies startup using the archive's normal channel.

### NuGet configuration in CLI unit tests

Use `NuGetTestHelper.CreateClient()` or `CreateService()` for tests that compose real NuGet configuration, and `NuGetTestHelper.LoadSettings()` for native settings assertions. These helpers preserve directory-level configuration inheritance while replacing the runner's user-wide settings with a controlled baseline and excluding machine-wide settings by default. Supply `TestMachineWideSettings` explicitly when testing machine-wide policy.

`TemporaryWorkspace.CreateForCli()` isolates Aspire settings, not NuGet settings. Do not change process-wide environment variables to isolate NuGet configuration in parallel tests.

## Coding Agents

Aspire uses GitHub Copilot automatic code review on pull requests. We expect Copilot review comments to be reviewed and addressed before merging, either by making the requested change or by explaining why a suggested change is not needed.

The Aspire repository also includes custom Copilot skills that team members and automation may run on PRs, even when the PR author is not using an AI coding agent. Contributors can get a head start by running the key skills before requesting review:

> [!NOTE]
> AI-based code review and end-to-end testing can help find issues earlier, but they are not a replacement for human review and manual testing. Contributors are still responsible for understanding their changes and verifying the scenarios they affect.

### [`code-review`](/.agents/skills/code-review/SKILL.md)

Reviews a PR for high-confidence problems only, such as bugs, security issues, correctness errors, performance regressions, missing boundary error handling, concurrency or resource issues, flaky test patterns, and repository convention violations. It avoids style nits and duplicate review comments.

### [`pr-testing`](/.agents/skills/pr-testing/SKILL.md)

Installs the Aspire CLI and packages from a PR's dogfood build, verifies the installed CLI matches the PR head commit, analyzes changed areas, proposes targeted happy-path and negative test scenarios, runs the selected scenarios locally or in the repo container runner, captures evidence, and can produce a PR testing report.

### [`cli-e2e-testing`](/.agents/skills/cli-e2e-testing/SKILL.md)

Guides Aspire CLI end-to-end test authoring and debugging with Hex1b terminal automation. It covers test structure, local `localhive` archive workflows, Docker-based execution, install modes, prompt detection, and asciinema recordings for failures.

### [`ci-test-failures`](/.agents/skills/ci-test-failures/SKILL.md)

Guides GitHub Actions test-failure diagnosis. It covers downloading failed job logs and artifacts, extracting failed tests from runs, investigating failures without filing issues, and creating or updating failing-test issues with the repo tooling.

Other repo skills can help with specialized work, but these are the main skills the Aspire team uses to evaluate PR quality, dogfoodability, CLI end-to-end coverage, and CI test failures.

## Development environments

### Using VS Code

Make sure you [build the repo](#build-the-repo) from command line at least once. Then use `./start-code.sh` (macOS and Linux) or `.\start-code.cmd` to start VS Code.

### Using Visual Studio

Make sure you [build the repo](#build-the-repo) from command line at least once using `.\build.cmd` (Windows). Then use `.\startvs.cmd` to start Visual Studio with the correct environment setup.

## Area-specific guidance

### Localization

Shared metadata in `Directory.Build.targets` automatically configures resource/designer pairs in each project's `Resources` and `Properties` directories. Add a neutral resource as `Name.resx` with its matching `Name.Designer.cs`; both files must exist before the shared generator metadata applies, and no per-file project entries are needed. Dotted neutral names such as `Errors.Validation.resx` are supported. Resource classes use `ResXFileCodeGenerator` (internal) by default. The Dashboard sets `ResxCodeGenerator` to `PublicResXFileCodeGenerator` to keep its resource classes public. Culture-specific files such as `Name.fr.resx` should not have checked-in designers and are not configured for designer generation. Unrelated designers such as `Settings.Designer.cs` and linked resources outside these project-local directories are unchanged. This is still Visual Studio custom-tool generation, not build-time source generation: keep the checked-in designer file synchronized with the neutral resource file.

If you are contributing to Aspire.Dashboard, please ensure that all strings are localized. If necessary,
create a new resx file under `src/Aspire.Dashboard/Resources`. To reference a string, ensure the `IStringLocalizer` for the resx file is
injected. An example is below:

```xml
@inject IStringLocalizer<Resources.ResxFile> Loc
...
<p>@Loc[Resources.ResxFile.YourStringHere]</p>
```

Note that injection doesn't happen until a component's `OnInitialized`, so if you are referencing a string from codebehind, you must wait to do that
until `OnInitialized`.

The `*.Designer.cs` files are checked in with the matching `*.resx` files. If you add, remove, or rename resources, update the matching designer file too. If the project has an `xlf` directory, run `dotnet build /t:UpdateXlf <path-to-project.csproj>` to update localization files instead of editing `*.xlf` files manually.

#### Find hardcoded text

The [C# report](#report-hardcoded-c-text) and [Dashboard report](#report-hardcoded-dashboard-text) find user-visible text that hasn't moved to a resource. In CI, look for **Hardcoded text report (advisory)**. Findings and incomplete scans don't block the PR. This is separate from the **RESX Translator Notes** CI check, which checks notes on new or changed resource strings.

Each finding prints `path:line:col: kind: "text"`. The local commands below opt in to `--fail-on-new`: exit `1` means findings not covered by the baseline, `2` means the scan couldn't run or was incomplete, and `0` means no new findings. Omit `--fail-on-new` to list findings without failing. A plain `dotnet build` doesn't run either check.

To fix a finding, add the English string to the relevant `Resources/*Strings.resx` and add a [translator note](#translator-notes). Use the generated resource property in the C# call, or a typed localizer lookup like `@Loc[nameof(ControlsStrings.SaveButton)]` in Razor. For JavaScript, pass localized text from the component, for example through a `data-` attribute, instead of falling back to English. For Fluent dialogs, pass localized labels rather than relying on library defaults. If the text isn't meant to be translated, explain why and use a narrow exclusion instead.

After removing existing debt, download the `hardcoded-text-report` artifact from the latest CI run. Copy `HardcodedTextBaseline.json` and `DashboardHardcodedTextBaseline.json` to `src/` as applicable. Review the diff before committing it. CI doesn't publish a replacement baseline for a scan that finds new text or is incomplete.

The checks cover known user-facing APIs, Razor markup, and Fluent confirmation text. CI doesn't scan Dashboard JavaScript: review catches new display fallbacks and Plotly labels using the [Dashboard localization rules](../.github/instructions/dashboard.instructions.md). Reviewers also use the [CLI](../.github/instructions/cli.instructions.md) and [hosting](../.github/instructions/hosting-core.instructions.md) rules for text the checks can't trace to the UI.

##### Report hardcoded C# text

`ASPIRELOC001` reports English written directly in C# and passed to an API whose text people see, like a resource command name, a CLI error or an interaction prompt. That text can't be localized until it moves to a resource.

The analyzer in `src/Aspire.Localization.Analyzers` emits `Info` diagnostics. The advisory CI job builds separately in report mode so an incomplete scan can't affect the required package build. To run the check locally, build in report mode with an empty directory, then run the report from the repository root:

```bash
rm -rf artifacts/hardcoded-text
./build.sh --restore --build /p:SkipNativeBuild=true /p:AspireHardcodedTextReportDir="$PWD/artifacts/hardcoded-text"
dotnet run eng/scripts/report-hardcoded-text.cs -- \
  --require-build-inventory --baseline src/HardcodedTextBaseline.json --fail-on-new
```

Without `--baseline`, the report lists every finding on one line with the file, line, column, user-facing API and text, followed by a count:

```text
src/Aspire.Cli/Commands/NewCommand.cs:343:45: IInteractionService.DisplayError(errorMessage): "Template '{0}' is not available. Ensure the required runtime is installed."
518 candidate(s) in 103 of 3389 C# file(s).
```

With `--baseline`, it lists only findings that `src/HardcodedTextBaseline.json` doesn't cover, and adds a line like `0 not in the baseline; 0 baseline entries can be lowered or removed.` The baseline stores a count per file, API and text instead of line numbers, so unrelated edits don't change it, and a second copy of baselined text still shows up as new. To refresh it locally, rebuild into an empty report directory and pass `--write-baseline src/HardcodedTextBaseline.json`. The report reads the last build's SARIF logs, so skipping the rebuild keeps the old text. Pass `--summary <file.md>` for counts by API, top-level `src` directory and file. `T` in the count line is the number of files the analyzer checked, not every file in `src`.

The report exits `2` when it can't run or would be incomplete:

- the directory has no SARIF logs, a log has no `ASPIRELOC002` status, or `--require-build-inventory` finds that the logs don't match the compilation markers written by the build
- the baseline is missing, isn't valid JSON, or lists the same entry twice or a count below 1
- the sink list is missing, empty, unreadable, has a line that can't be parsed, or has an entry that matches no API in any built project
- the analyzer threw an exception, which report mode records in the status instead of failing the build
- `--write-baseline` would drop entries for a file that still exists but wasn't analyzed, like a project that didn't build

`ASPIRELOC002` is an `Info` status that each project reports once in report mode, with the files it analyzed and the sink entries it found. A malformed source path in SARIF also makes the report incomplete. Set `EnableAspireHardcodedTextAnalyzer=true` to see findings as IDE suggestions instead.

Only the APIs listed in [`src/HardcodedTextSinks.txt`](../src/HardcodedTextSinks.txt) are checked: resource command text and results, resource URL labels, health check descriptions, AppHost interaction prompts, publish and deploy step text, Aspire CLI `IInteractionService` output and prompts, direct Spectre.Console markup, table columns and titles, dashboard labels built in C#, and `System.CommandLine` descriptions and parse errors. IDs, machine output and logs aren't listed, so plain `Console.Write*` and Spectre `Write*` calls aren't checked. The analyzer checks literals, constants, interpolated strings, concatenation, `?:`, `??`, `switch` expressions, arrays, `string.Concat`/`Join` and the format string of `string.Format`. It reports each branch on its own. Text needs a word of two or more letters. Numbered holes like `{0}` are ignored, and so are Spectre markup tags for APIs that render markup. Values from resources, variables, method calls and `nameof` aren't reported. Add an API when Aspire code passes it text that people read as written, even if every call today already uses a resource, so new hardcoded text is caught. To check another API, add a line like `Namespace.Type.Method(parameter)`, `Namespace.Type..ctor(parameter)` or `Namespace.Type.Property`. Append `; markup` if the text is always rendered as Spectre markup, or `; markup=allowMarkup` if that depends on the call's `allowMarkup` argument. To skip findings that aren't text to translate, add `!file <path>`, `!text <text>` or `!text-prefix <text>` with a `#` comment on the line above explaining why. Comments are whole lines only, so `!text C#` keeps its `#`. For example, the list skips the hidden `aspire render` smoke-test command, `[[DEBUG]]` pipeline traces and literal shell commands.

Use `Namespace.Type.Method; return` for a known string factory whose result is shown to users indirectly. The analyzer checks its return expression and the initializers of locals used only there. It doesn't trace general calls or exception messages.

##### Report hardcoded Dashboard text

From the repository root, run:

```bash
dotnet run eng/scripts/report-dashboard-hardcoded-text.cs -- \
  --baseline src/DashboardHardcodedTextBaseline.json --fail-on-new
```

The report checks literal text in Dashboard `.razor` markup and display attributes like `Title`, `Placeholder`, `AriaLabel`, and `TooltipText`. It ignores component IDs, classes, non-display `data-*` attributes, and known invariant values. It also checks literal arguments and English defaults in Fluent confirmation calls. It doesn't evaluate arbitrary C# expressions or render the Dashboard.

This check doesn't need a build. To refresh its baseline locally after fixing text, pass `--write-baseline src/DashboardHardcodedTextBaseline.json`. A Razor parse error marks the report incomplete and prevents a baseline write. The [C# report](#report-hardcoded-c-text) separately checks Dashboard code-behind and view models where text goes to a listed API.

#### Translator notes

Add or update the translator note when you add or change English text. Say where the text appears and, if a label is ambiguous, whether it names an action or describes a state. For each placeholder, use its index (for example, `{0}` even if formatted as `{0:N2}`) and describe what it contains with an example. Identify literal commands, flags, URLs, or other tokens that must stay unchanged. Where possible, pass executable text as a placeholder instead of embedding it in the translation.

Use a `<comment>` on the English `.resx` entry:

```xml
<data name="StartResource" xml:space="preserve">
  <value>Start</value>
  <comment>Button in a Dashboard Resources row. "Start" is an action, not a status.</comment>
</data>
<data name="FollowLogsHint" xml:space="preserve">
  <value>To follow logs for {0}, run {1}.</value>
  <comment>CLI hint after a resource starts. {0} is the resource name (for example, api). {1} is the runnable command (for example, aspire logs api --follow); keep it unchanged.</comment>
</data>
```

If a value contains markup or formatting, such as Markdown, Spectre.Console markup, or HTML, say so in the note and identify the syntax that must stay unchanged. Keep commands, flags, fixed URLs, and other text that must not be translated out of the `.resx` value. Leave them out of the message if they aren't needed. Otherwise, pass them from code as numbered placeholders, as `{1}` does in `FollowLogsHint` above, so translators can move them within the sentence.

Every build of a project under `src/` checks translator notes, locally and in CI. A neutral `.resx` string (one with a matching `*.Designer.cs`) under `src/` needs a non-empty `<comment>` that mentions each `{N}` placeholder; otherwise `dotnet build` reports `RESXNOTE001` in the build output and the IDE error list, at the entry. The check verifies that a note is present and mentions each placeholder; reviewers still check whether the note is useful.

Strings that had no usable note when the check was added are exempt through [`eng/ResxTranslatorNotes/baseline.txt`](/eng/ResxTranslatorNotes/baseline.txt). Each entry is a resource key and a hash of its English value. The file path in each entry is informational, so moving or renaming a `.resx` file keeps its exemptions. A string is exempt whenever its key and exact English value match any entry, in any file. That means:

- A new string, or a changed English value, needs a note unless the new key and value happen to match another entry.
- Reverting a value to its baselined text, or re-adding a deleted string with its original key and text, makes it exempt again.
- Note-only edits never fail the check, as long as the note still mentions each placeholder.

Don't add entries; add a note instead. Stale entries are ignored, so you don't need to remove an entry when you add a note to that string, but you can. [#23227](https://github.com/microsoft/aspire/issues/23227) tracks adding notes to the remaining strings and removing the baseline.

For a VS Code manifest string in `extension/package.nls.json`, use a `message` and a `comment` array:

```json
{
  "command.restore": {
    "message": "Restore packages",
    "comment": ["Command Palette action that restores the AppHost's dependencies."]
  }
}
```

Keep `extension.description` and any other key referenced by a top-level manifest field such as `description` as a plain string. `vsce` substitutes those placeholders verbatim when it builds the Marketplace metadata, so the object form would replace the field with an object instead of text.

For extension runtime text in `extension/src/loc/strings.ts`, put the note on the call with the object form of `vscode.l10n.t`:

```ts
export const runProject = (projectName: string) => vscode.l10n.t({
    message: 'Run {0}',
    args: [projectName],
    comment: 'AppHost action in the Aspire panel. {0} is the AppHost name (for example, Shopping.AppHost).',
});
```

Keep the comment on one line; the note check enforces this. VS Code looks up the translation by `message`, or by `message/comment` when there's a comment. Line breaks in a note are dropped when the translation is imported, so a comment string with a line break in it never matches its translation. Because the comment is part of the key, editing the English text or the comment of an existing string changes its key: OneLoc gets a new unit to translate and the old translation stops applying until it does. Edit a comment on purpose when you want a string retranslated, and avoid casual comment edits that would throw away a good translation. Don't hand-edit targets in the locale `.xlf` files; the next OneLoc handback overwrites them.

PR CI checks new and changed VS Code strings for translator notes. A new `vscode.l10n.t` call, or one whose English message changed, needs a one-line `comment` that mentions every `{0}` or `{name}` placeholder, as in the example above.

New or changed `extension/package.nls.json` entries need a non-empty `comment` array that mentions every `{0}` placeholder, for example `"command.restart": { "message": "Restart", "comment": ["Command Palette action."] }`. Keys used by top-level manifest fields such as `extension.description` must stay plain strings, so the check lists them without requiring a note and fails if one is converted to the object form. Formatting, key order, moved calls, and switching unchanged text to the object form don't count as changes. Editing or removing a note does, so the edited note still has to be there and mention every placeholder. From the repository root, after `yarn install` in `extension/`, run it against the merge base with your PR's target branch:

```bash
target=origin/main  # use origin/release/X.Y for a PR targeting a release branch
node extension/scripts/check-translator-notes.cjs --base "$(git merge-base "$target" HEAD)"
```

It checks your working tree by default. Pass `--head HEAD` to check only committed changes.

#### Translation handback report

OneLoc returns translations as XLF-only PRs. PR CI checks changed translations in `src/**/*.xlf` and `extension/loc/xlf/*.xlf` against their English source and reports each broken string as a warning and in the job summary, with its file, ID, and language. It doesn't fail the PR. Fix the English resource instead, as described below, so the next handback is correct.

Pass commands, option names, configuration keys, and fixed URLs as format arguments. For example, localize `Run '{0}' to start your AppHost.` and pass `aspire run` from code. For a Markdown link with a translatable label, keep the label in the resource and pass the destination as an argument. Keep terminal styling at the output call rather than in the translation.

The report flags a translation when it:

- changes the set of placeholders such as `{0}` or `{name}`, or adds an invalid format item or stray brace;
- changes Spectre styles such as `[yellow]...[/]`, or adds markup Spectre can't parse to an Aspire CLI string (option and argument help is written as plain text, so it's exempt);
- changes or misnests HTML tags, changes inline XLIFF elements, or breaks a Markdown link, its target, its text, or a ``` code fence;
- drops or alters the content of a code span, a `--flag`, a URL, or a quoted `aspire`/`dotnet`/`npm` command.

Reordering placeholders and tags is fine. So is changing the quotes around a command or code span, or attaching a particle after a URL or flag. Provisional wording is accepted. A translation is checked when its text changes, and also when a handback marks an unchanged translation as reviewed (for example, from `needs-review-translation` to `translated`), so a string sent back for review still reports if it comes back broken.

For VS Code manifest strings in `extension/loc/xlf/*.xlf` (the `package` section), `yarn run localize` restores Markdown link targets such as `command:aspire-vscode.add` from English. The report skips targets that import can repair and warns when an unrepairable link causes VS Code to show English. The report still checks placeholders and markup, including in runtime strings (the `bundle` section). The importer separately checks the required values in debugger and language model tool descriptions; the report doesn't duplicate those schema rules.

Don't edit translated `<target>` text by hand: OneLoc overwrites it on the next handback. In PRs that OneLoc didn't open, the report also lists translations that changed or were removed while their English source didn't. That includes removing a target or its whole unit, but not an `UpdateXlf` reset to English with `state="new"`. A backport that copies a OneLoc handback shows up there too; you can ignore those. For a RESX string, change its translator note if the note needs to change, or move it to a new resource key with the same English if it doesn't. For a VS Code manifest string, give it a new key: `yarn run localize` preserves the old translation state on a note-only change. For a VS Code runtime string, the message and comment together determine the key.

Run it locally against the branch you're merging into:

```bash
target=origin/main # or the release branch your PR targets
dotnet run eng/scripts/check-xlf-handbacks.cs -- --base "$(git merge-base "$target" HEAD)"
```

### Integrations

Please check the [Aspire integrations contribution guidelines](/src/Components/README.md) if you intend to make contributions to a new or existing Aspire integration.

### Native build

The default build includes native builds for `Aspire.Cli` which produces Native AOT binaries for some platforms. These projects are in `eng/clipack/Aspire.Cli.*`.

By default it builds the CLI native project for the current Runtime Identifier. Specific RIDs can be specified by setting `$(TargetRids)` to a colon separated list like `/p:TargetRids=osx-x64:osx-arm64`.

Native build can be disabled with `/p:SkipNativeBuild=true`. To build only the native bits, use `/p:SkipManagedBuild=true`.

### Building the VS Code extension

The Aspire VS Code extension lives under `extension/`. See [extension/CONTRIBUTING.md](/extension/CONTRIBUTING.md) for the full extension contributor guide, including the extension-only inner loop (no .NET build required), project structure, running tests, and localization rules.

To build the extension through the repo build, make sure Node.js, yarn, and `vsce` are on your PATH, then run:

```bash
./build.sh --build-extension  # macOS/Linux
.\build.cmd /p:BuildExtension=true # Windows
```

This runs the `extension/Extension.proj` build, installs extension dependencies with the checked-in `yarn.lock`, compiles the extension, and creates the VSIX artifacts under `artifacts/packages/Debug/vscode`.

For extension inner-loop development, you can work directly in the extension folder:

```bash
cd extension
yarn install --frozen-lockfile --non-interactive
yarn compile
```

Use `yarn watch` while editing TypeScript. When adding or changing user-facing extension text, put manifest strings in `extension/package.nls.json` and runtime strings in `extension/src/loc/strings.ts`, then run `yarn run localize`. For VSIX signing and release packaging details, see [extension-signing.md](/docs/extension-signing.md).

## Trying your changes locally

### Running the Aspire CLI from source

For a fast in-repo development loop, use `run-aspire.sh` (macOS and Linux) or `run-aspire.cmd` (Windows). The wrapper runs the CLI from the current worktree without installing it, preserves your current directory, and forwards any Aspire command:

```bash
cd playground/rust
../../run-aspire.sh restore
../../run-aspire.sh run
```

On Windows, use `..\..\run-aspire.cmd` instead. Use [`localhive`](#creating-a-local-aspire-build-with-localhive) when you need to validate the complete locally built product, including packages and the bundle payload.

To debug the CLI in VS Code, install the Microsoft C# extension, open the repository root, and select **Debug Aspire CLI** in **Run and Debug**. Set a breakpoint and press <kbd>F5</kbd>. The launch configuration builds the CLI in Debug mode and runs the managed assembly in the integrated terminal so interactive prompts work.

The configuration defaults to `--help`. Edit `args` in [`.vscode/launch.json`](../.vscode/launch.json) to pass a command and its options as separate array entries. For app-specific commands such as `run`, also set `cwd` to the directory containing your AppHost. Follow the [VS Code setup instructions](#using-vs-code) if the repository SDK is not available.

### Generating local NuGet packages

If you only need package outputs, it can be useful to generate the NuGet packages in a local folder and use it as a package source from a separate Aspire-based project or solution. If you want to validate a complete locally-built Aspire product, including the CLI, templates, package hive, and bundle payload, use [`localhive`](#creating-a-local-aspire-build-with-localhive) instead.

To do so simply execute:
`./build.sh --pack` (macOS and Linux) or `.\build.cmd --pack` (Windows)

This will generate all the packages in the folder `./artifacts/packages/Debug/Shipping`. At this point from your solution folder run:

```shell
dotnet nuget add source my_aspire_folder/artifacts/packages/Debug/Shipping
```

Or edit the `NuGet.config` file and add this line to the `<packageSources>` list:

```xml
<add key="aspire-dev" value="my_aspire_folder/artifacts/packages/Debug/Shipping" />
```

### Creating a local Aspire build with `localhive`

Use `localhive` when you want a fully usable Aspire product from your local source tree, not just a folder of NuGet packages. The script builds and packs the Aspire packages, creates an Aspire hive, builds the bundle payload, and installs a locally-built Aspire CLI. The CLI then discovers the hive as a channel, so commands like `aspire new`, `aspire add`, and `aspire init` use the packages produced by your custom build.

Prefer using an explicit output directory so your custom build stays isolated and does not overwrite the default Aspire install under `$HOME/.aspire`:

```bash
./localhive.sh -c Release -n my-feature -o ./artifacts/localhive/my-feature
export PATH="$PWD/artifacts/localhive/my-feature/bin:$PATH"
aspire --version
```

On Windows:

```powershell
.\localhive.ps1 -c Release -n my-feature -o .\artifacts\localhive\my-feature
$env:PATH = "$(Resolve-Path .\artifacts\localhive\my-feature\bin);$env:PATH"
aspire --version
```

To create a standalone portable build that can be copied to another machine, add a target RID and the archive flag:

```bash
./localhive.sh -c Release -n my-feature -o ./artifacts/localhive/linux-x64 -r linux-x64 --archive
```

On Windows:

```powershell
.\localhive.ps1 -c Release -n my-feature -o .\artifacts\localhive\win-x64 -r win-x64 -Archive
```

The archive contains the CLI, local package hive, and bundle payload needed for that build. After extracting it on the target machine, run the `aspire` binary from the extracted `bin` directory.

## Tips and known issues

Make sure you have started Docker before trying to run an Aspire app.

For information on who can help in PRs and issues, see the [area owners](/docs/area-owners.md) page.

See the [tips and known issues](/docs/tips-and-known-issues.md) page.

### Package validation

When creating a new integration, package validation will automatically try to download a previous version of the package to ensure you didn't break compat. As a result you might get the following build error:

```shell
error NU1101: Unable to find package [NEW PACKAGE NAME]. No packages exist with this id in source(s): dotnet-eng, dotnet-public, dotnet9, dotnet10, dotnet9-transport. PackageSourceMapping is enabled, the following source(s) were not considered: dotnet-libraries.
```

To prevent this the new package needs this line to be added to the `.csproj`:

```xml
<EnablePackageValidation>false</EnablePackageValidation>
```
