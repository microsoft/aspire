# Hardcoded user-facing text analyzer (ASPIRELOC001)

`ASPIRELOC001` finds English written directly in C# and passed to an API whose text people see, like a dashboard command name, a CLI error or an interaction prompt. That text can't be localized until it moves to a resource.

The rule is report-only. It's an `Info` diagnostic that never fails a build, and it's off in ordinary builds. Once the findings have been reviewed for false positives, the baseline below can be used to make new findings blocking.

## What gets reported

The analyzer lives in `src/Aspire.Localization.Analyzers`. `src/Directory.Build.targets` adds it to C# projects under `src/` (except Roslyn components) when you build in report mode (below) or set `EnableAspireHardcodedTextAnalyzer=true`, for example to see the findings as IDE suggestions. Ordinary builds don't load it, so editing the sink list doesn't make every project look changed to CI test selection. It doesn't depend on `SkipAspireIntegrationAnalyzersReference`, which only covers `Aspire.Hosting*` projects and polyglot export checks. A project can set `EnableAspireHardcodedTextAnalyzer` to `false` to stay out of the report.

Only members listed in [`src/HardcodedTextSinks.txt`](../../src/HardcodedTextSinks.txt) are checked. IDs, machine output and tooling logs aren't listed, so they aren't reported. The list covers:

- Resource commands: `WithCommand`, `WithHttpCommand` and `WithProcessCommand` display names, `ResourceCommandAnnotation`, `CommandOptions`, command progress and `CommandResults` messages.
- The AppHost `IInteractionService` prompts and their input and button labels.
- Publish and deploy step and task text from `IPipelineActivityReporter`, `IReportingStep`, `IReportingTask`, `PublishingExtensions` and `PublishCompletionOptions`, and `PipelineSummary` labels.
- Aspire CLI `IInteractionService` messages, statuses and prompts, and Spectre prompt validation errors.
- `System.CommandLine` command, option and argument descriptions (including CLI `BaseCommand` descriptions) and parse errors.

A value is reported when the text written in source has a word of two or more letters. That covers literals, constants, interpolated strings, concatenation, `?:`, `??`, `switch` expressions, arrays, `string.Concat`/`Join` and the format string of `string.Format`. The other `string.Format` arguments are treated as data, like file names or option values, and aren't reported. Numbered format holes like `{0}` are ignored; other braces, like JSON, still count as text. Spectre.Console markup tags like `[bold]` are ignored when the sink renders markup, so `"[bold]{0}[/]"` isn't reported there. Escaped brackets like `[[Warning]]` still count as text. Strings passed through a wrapper created at the call, like `new MarkdownString("...")`, are checked too. Each branch of a `?:`, `??` or `switch` is reported on its own, so new text next to baselined text still counts. Values from resources, variables, other method calls and `nameof` aren't reported.

Overrides, interface implementations and extension methods called with instance syntax match the member they come from.

To check another API, add a line to `HardcodedTextSinks.txt`:

```text
Namespace.Type.Method(parameter)        # any overload of Method
Namespace.Type..ctor(parameter)         # constructor parameter
Namespace.Type.Property                 # property assignment
Namespace.Type.Method(parameter); markup  # text is always rendered as Spectre.Console markup
Namespace.Type.Method(parameter); markup=allowMarkup  # markup only when the call passes allowMarkup: true
```

`HardcodedTextAnalyzerTests.RepositorySinkListHostingEntriesExist` fails when an `Aspire.Hosting` entry no longer matches a real member, so a renamed API doesn't quietly drop out of the report.

## Producing a report

Build with an empty report directory:

```bash
rm -rf artifacts/hardcoded-text
./build.sh --build /p:SkipNativeBuild=true /p:AspireHardcodedTextReportDir=$PWD/artifacts/hardcoded-text
```

Each project writes a SARIF log to that directory. Report builds always recompile, since the compiler only writes the log when it runs. Start from an empty directory so logs from removed projects don't add stale findings; the tool warns when it sees logs written more than an hour apart. Summarize the logs and compare them with the baseline:

```bash
dotnet run tools/scripts/HardcodedTextReport.cs -- artifacts/hardcoded-text \
  --baseline src/HardcodedTextBaseline.json \
  --summary artifacts/hardcoded-text/summary.md
```

`--baseline` lists findings the baseline doesn't cover and baseline entries that are no longer needed. `--write-baseline <file>` writes the current findings as a new baseline. The tool exits with `0` whatever it finds; it only fails when the arguments are wrong or the directory has no SARIF logs.

## Baseline

[`src/HardcodedTextBaseline.json`](../../src/HardcodedTextBaseline.json) records the current findings. Each entry is a file, a sink and the reported text, with a count. Line numbers aren't stored, so unrelated edits don't churn the baseline. The count means a second copy of baselined text in the same file still shows up as new, so old findings can't hide new ones.

When you move text to a resource, regenerate the baseline so its entry goes away.
