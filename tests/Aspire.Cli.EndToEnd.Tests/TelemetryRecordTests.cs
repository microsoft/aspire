// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.EndToEnd.Tests.Helpers;
using Hex1b.Automation;
using Hex1b.Input;
using Xunit;

namespace Aspire.Cli.EndToEnd.Tests;

/// <summary>
/// End-to-end tests for <c>aspire otel record</c>, the headless OTLP recorder, with the installed bundle.
/// </summary>
public sealed class TelemetryRecordTests(ITestOutputHelper output)
{
    // One OTLP/HTTP JSON export request with a single span. The IDs are hex, as OTLP JSON requires.
    private const string SpanPayload =
        """{"resourceSpans":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"recorded-app"}}]},"scopeSpans":[{"scope":{"name":"e2e"},"spans":[{"traceId":"5b8efff798038103d269b633813fc60c","spanId":"eee19b7ec3c1b174","name":"recorded-span","kind":1,"startTimeUnixNano":"1700000000000000000","endTimeUnixNano":"1700000001000000000"}]}]}]}""";

    [Fact]
    [CaptureWorkspaceOnFailure]
    public async Task RecordDetached_StopThenOpenInDashboard_ShowsRecordedSpan()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);
        var workspace = TemporaryWorkspace.Create(output);

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, mountDockerSocket: false, workspace: workspace);

        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);
        await auto.InstallAspireCliAsync(strategy, counter);

        // Explicit OTLP ports keep the recorder clear of the dashboard started later in this test.
        await auto.TypeAsync("aspire otel record --detach --output recording --otlp-grpc-url http://localhost:14317 --otlp-http-url http://localhost:14318");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter, TimeSpan.FromMinutes(2));

        await auto.TypeAsync($"printf '%s' '{SpanPayload}' > span.json");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // Assertions use exit statuses, which the prompt shows as `[N OK]` or `[N ERR:code]`, rather than echoed
        // markers: the terminal also shows the typed command, so a marker in it would match before the command ran.
        await auto.TypeAsync("test \"$(curl -sS -o /dev/null -w '%{http_code}' -H 'Content-Type: application/json' --data @span.json http://localhost:14318/v1/traces)\" = 200");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter, TimeSpan.FromSeconds(30));

        // A trailing separator names the same recording as the path it was started with.
        await auto.TypeAsync("aspire otel record stop --output recording/");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("Recording saved", timeout: TimeSpan.FromMinutes(2));
        await auto.WaitForSuccessPromptAsync(counter);

        await auto.TypeAsync("ls recording && grep -q 'recorded-span' recording/traces.jsonl");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // Open the recording in a dashboard. A known browser token lets the test build the dashboard URL.
        var browserToken = "testtoken1234567890abcdef12345678";
        await auto.TypeAsync($"export DASHBOARD__FRONTEND__BROWSERTOKEN={browserToken}");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        var dashboardLogPath = $"/workspace/{workspace.WorkspaceRoot.Name}/dashboard.log";
        await auto.TypeAsync($"aspire dashboard run --file recording > {dashboardLogPath} 2>&1 &");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        await auto.TypeAsync("DASHBOARD_PID=$!");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // The recording is imported in the background after the dashboard starts, so poll until the span shows up.
        var dashboardUrl = $"http://localhost:18888/login?t={browserToken}";
        await auto.TypeAsync($"for i in $(seq 1 60); do aspire otel spans --format json --dashboard-url \"{dashboardUrl}\" 2>/dev/null | grep -q 'recorded-span' && break; sleep 1; done; aspire otel spans --format json --dashboard-url \"{dashboardUrl}\" | grep -q 'recorded-span'");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter, TimeSpan.FromMinutes(3));

        await auto.TypeAsync("kill $DASHBOARD_PID 2>/dev/null; wait $DASHBOARD_PID 2>/dev/null; true");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);
    }

    [Fact]
    [CaptureWorkspaceOnFailure]
    public async Task RecordCommand_PropagatesExitCodeAndStopsOnCtrlC()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);
        var workspace = TemporaryWorkspace.Create(output);

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, mountDockerSocket: false, workspace: workspace);

        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);
        await auto.InstallAspireCliAsync(strategy, counter);

        // The recorded command's exit code becomes the CLI's, and the recording is still saved.
        // Assertions use exit statuses, which the prompt shows as `[N OK]` or `[N ERR:code]`, rather than echoed
        // markers: the terminal also shows the typed command, so a marker in it would match before the command ran.
        await auto.TypeAsync("aspire otel record --output exit-code -- sh -c 'exit 3'; test $? -eq 3");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter, TimeSpan.FromMinutes(2));

        await auto.TypeAsync("test -f exit-code/recording.json");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // Ctrl+C reaches both the CLI and the command. The command stops, and the recording is saved.
        // The quotes split the marker in the typed command, so only the command's own output matches it. Waiting for it
        // makes Ctrl+C arrive while the command runs, not while the recorder is still starting.
        await auto.TypeAsync("aspire otel record --output interrupted -- sh -c 'echo COMMAND_\"STARTED\"; sleep 600'; test $? -eq 130");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("COMMAND_STARTED", timeout: TimeSpan.FromMinutes(2));
        await auto.Ctrl().KeyAsync(Hex1bKey.C);
        await auto.WaitForSuccessPromptAsync(counter, TimeSpan.FromMinutes(2));

        await auto.TypeAsync("test -f interrupted/recording.json");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);
    }
}
