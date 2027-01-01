// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Commands;
using Aspire.Cli.Resources;
using Aspire.Cli.Tests.TestServices;
using Aspire.Hosting.Backchannel;
using Aspire.Cli.Tests.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Cli.Tests.Commands;

public class TerminalCommandTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task TerminalCommand_Help_Works()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("terminal --help");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task TerminalCommand_WhenNoSubcommand_PrintsHelpAndFails()
    {
        // The 'terminal' parent command is non-runnable; it prints help when invoked
        // alone and returns InvalidCommand to mirror the DashboardCommand pattern.
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("terminal");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.NotEqual(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task TerminalAttachCommand_WhenNoResourceArgument_FailsParsing()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("terminal attach");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.NotEqual(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task TerminalCommand_WhenNoAppHostRunning_ReturnsSuccess()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("terminal attach myresource");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Mirrors the LogsCommand behavior: no running AppHost is informational, not an error.
        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task TerminalCommand_WhenAppHostLacksTerminalsV1Capability_ReturnsAppHostIncompatible()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var (provider, _) = CreateProviderWithBackchannel(
            workspace,
            backchannel =>
            {
                backchannel.SupportsTerminalsV1 = false;
            });
        using (provider)
        {
            var command = provider.GetRequiredService<RootCommand>();
            var result = command.Parse("terminal attach myresource");
            var exitCode = await result.InvokeAsync().DefaultTimeout();

            Assert.Equal(CliExitCodes.AppHostIncompatible, exitCode);
        }
    }

    [Fact]
    public async Task TerminalCommand_WhenResourceNotFound_ReturnsInvalidCommand()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var (provider, _) = CreateProviderWithBackchannel(
            workspace,
            backchannel =>
            {
                backchannel.ResourceSnapshots = [];
            });
        using (provider)
        {
            var command = provider.GetRequiredService<RootCommand>();
            var result = command.Parse("terminal attach does-not-exist");
            var exitCode = await result.InvokeAsync().DefaultTimeout();

            Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        }
    }

    [Fact]
    public async Task TerminalCommand_WhenTerminalNotAvailable_ReturnsInvalidCommand()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var (provider, _) = CreateProviderWithBackchannel(
            workspace,
            backchannel =>
            {
                backchannel.ResourceSnapshots = [CreateSnapshot("myresource")];
                backchannel.TerminalInfoResponse = new GetTerminalInfoResponse
                {
                    IsAvailable = false,
                    Replicas = null
                };
            });
        using (provider)
        {
            var command = provider.GetRequiredService<RootCommand>();
            var result = command.Parse("terminal attach myresource");
            var exitCode = await result.InvokeAsync().DefaultTimeout();

            Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        }
    }

    [Fact]
    public async Task TerminalCommand_WhenReplicasArrayEmpty_ReturnsInvalidCommand()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var (provider, _) = CreateProviderWithBackchannel(
            workspace,
            backchannel =>
            {
                backchannel.ResourceSnapshots = [CreateSnapshot("myresource")];
                backchannel.TerminalInfoResponse = new GetTerminalInfoResponse
                {
                    IsAvailable = true,
                    Replicas = []
                };
            });
        using (provider)
        {
            var command = provider.GetRequiredService<RootCommand>();
            var result = command.Parse("terminal attach myresource");
            var exitCode = await result.InvokeAsync().DefaultTimeout();

            Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        }
    }

    [Theory]
    [InlineData("terminal attach myresource --replica 0")]
    [InlineData("terminal attach myresource -r 1")]
    [InlineData("terminal tape play myresource --tape-file probe.tape --replica 0")]
    [InlineData("terminal tape play myresource --tape-file probe.tape -r 1")]
    public void TerminalCommand_LegacyReplicaOptionsAreAcceptedButHidden(string arguments)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var result = provider.GetRequiredService<RootCommand>().Parse(arguments);

        Assert.Empty(result.Errors);
        var replicaOption = Assert.Single(result.CommandResult.Command.Options, option => option.Name == "--replica");
        Assert.True(replicaOption.Hidden);
        Assert.Contains("-r", replicaOption.Aliases);
    }

    [Theory]
    [InlineData("--replica")]
    [InlineData("-r")]
    public async Task TerminalAttachCommand_UnavailableLegacyReplica_ReturnsInvalidCommand(string option)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var interaction = new TestInteractionService();
        var (provider, _) = CreateProviderWithBackchannel(
            workspace,
            backchannel =>
            {
                backchannel.ResourceSnapshots =
                [
                    CreateSnapshot("myresource-abc123", "myresource"),
                    CreateSnapshot("myresource-def456", "myresource")
                ];
                backchannel.TerminalInfoResponse = new()
                {
                    IsAvailable = true,
                    Replicas =
                    [
                        new() { ReplicaIndex = 0, Label = "myresource-0", ConsumerUdsPath = "unused", IsAlive = true },
                        new() { ReplicaIndex = 1, Label = "myresource-1", ConsumerUdsPath = "unused", IsAlive = true }
                    ]
                };
            },
            options => options.InteractionServiceFactory = _ => interaction);
        using (provider)
        {
            var result = provider.GetRequiredService<RootCommand>().Parse(
                $"terminal attach myresource {option} 7");

            Assert.Empty(result.Errors);
            Assert.Equal(CliExitCodes.InvalidCommand, await result.InvokeAsync().DefaultTimeout());
            Assert.Equal(
                [string.Format(TerminalCommandStrings.ReplicaNotFound, 7, "myresource", "0, 1")],
                interaction.DisplayedErrors);
        }
    }

    [Fact]
    public async Task TerminalCommand_DisplayNameMatchesParentResource()
    {
        // Terminal discovery still requires the parent model name for a singleton
        // whose DCP instance name differs from its display name.
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        string? capturedResourceName = null;

        var (provider, backchannel) = CreateProviderWithBackchannel(
            workspace,
            bc =>
            {
                bc.ResourceSnapshots =
                [
                    CreateSnapshot("myresource-0", displayName: "myresource")
                ];
                bc.TerminalInfoResponse = new GetTerminalInfoResponse
                {
                    IsAvailable = false
                };
            });
        using (provider)
        {
            // Wrap the test backchannel's terminal info call to capture the canonical name.
            var monitor = (TestAuxiliaryBackchannelMonitor)provider.GetRequiredService<IAuxiliaryBackchannelMonitor>();
            var capturing = new CapturingTerminalAppHostBackchannel(backchannel, name => capturedResourceName = name);
            monitor.ClearConnections();
            monitor.AddConnection("socket.hash1", capturing);

            var command = provider.GetRequiredService<RootCommand>();
            var result = command.Parse("terminal attach myresource");
            var exitCode = await result.InvokeAsync().DefaultTimeout();

            // IsAvailable=false → InvalidCommand, but we should see the canonical
            // parent name "myresource" passed to GetTerminalInfoAsync, not "myresource-0".
            Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
            Assert.Equal("myresource", capturedResourceName);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(" --non-interactive")]
    public async Task TerminalCommand_AmbiguousDisplayName_ReturnsInvalidCommandWithoutPrompting(string options)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var interaction = new TestInteractionService
        {
            PromptForSelectionCallback = (_, _, _, _) => throw new InvalidOperationException("Unexpected replica prompt.")
        };
        var (provider, _) = CreateProviderWithBackchannel(
            workspace,
            backchannel =>
            {
                backchannel.ResourceSnapshots =
                [
                    CreateSnapshot("myresource-abc123", "myresource"),
                    CreateSnapshot("myresource-def456", "myresource")
                ];
                backchannel.TerminalInfoResponse = new GetTerminalInfoResponse
                {
                    IsAvailable = true,
                    Replicas =
                    [
                        new TerminalReplicaInfo
                        {
                            ReplicaIndex = 0,
                            Label = "myresource-0",
                            ConsumerUdsPath = "/tmp/does-not-exist-0.sock",
                            IsAlive = true
                        },
                        new TerminalReplicaInfo
                        {
                            ReplicaIndex = 1,
                            Label = "myresource-1",
                            ConsumerUdsPath = "/tmp/does-not-exist-1.sock",
                            IsAlive = true
                        }
                    ]
                };
            },
            options => options.InteractionServiceFactory = _ => interaction);
        using (provider)
        {
            var command = provider.GetRequiredService<RootCommand>();
            var result = command.Parse("terminal attach myresource" + options);
            var exitCode = await result.InvokeAsync().DefaultTimeout();

            Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
            Assert.Equal(
                [string.Format(TerminalCommandStrings.ResourceAmbiguous, "myresource", "myresource-abc123, myresource-def456")],
                interaction.DisplayedErrors);
        }
    }

    [Fact]
    public async Task TerminalPsCommand_WhenNoAppHostRunning_ReturnsSuccess()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("terminal ps");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Mirrors TerminalAttachCommand: no running AppHost is informational, not an error.
        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task TerminalPsCommand_WhenAppHostLacksTerminalsV1Capability_ReturnsAppHostIncompatible()
    {
        // Older AppHosts that pre-date the 'terminals.v1' capability return
        // SupportsTerminalsV1=false; the command must surface that explicitly rather
        // than misleadingly listing nothing.
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var (provider, _) = CreateProviderWithBackchannel(
            workspace,
            backchannel =>
            {
                backchannel.SupportsTerminalsV1 = false;
            });
        using (provider)
        {
            var command = provider.GetRequiredService<RootCommand>();
            var result = command.Parse("terminal ps");
            var exitCode = await result.InvokeAsync().DefaultTimeout();

            Assert.Equal(CliExitCodes.AppHostIncompatible, exitCode);
        }
    }

    [Fact]
    public async Task TerminalPsCommand_WhenNoTerminalsRegistered_ReturnsSuccess()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var (provider, _) = CreateProviderWithBackchannel(
            workspace,
            backchannel =>
            {
                backchannel.ListTerminalsResponse = new ListTerminalsResponse
                {
                    ResourceTerminals = [],
                    AppHostTerminals = []
                };
            });
        using (provider)
        {
            var command = provider.GetRequiredService<RootCommand>();
            var result = command.Parse("terminal ps");
            var exitCode = await result.InvokeAsync().DefaultTimeout();

            Assert.Equal(CliExitCodes.Success, exitCode);
        }
    }

    [Fact]
    public async Task TerminalPsCommand_WhenTerminalsPresent_RendersTableSuccessfully()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var (provider, _) = CreateProviderWithBackchannel(
            workspace,
            backchannel =>
            {
                backchannel.ListTerminalsResponse = new ListTerminalsResponse
                {
                    AppHostTerminals = [],
                    ResourceTerminals =
                    [
                        new TerminalSummary
                        {
                            ResourceName = "myresource",
                            DisplayName = "myresource",
                            ConfiguredColumns = 120,
                            ConfiguredRows = 30,
                            IsHostReachable = true,
                            Replicas =
                            [
                                new TerminalReplicaInfo
                                {
                                    ReplicaIndex = 0,
                                    Label = "myresource-0",
                                    ConsumerUdsPath = "/tmp/r0.sock",
                                    IsAlive = true,
                                    CurrentColumns = 130,
                                    CurrentRows = 32,
                                    AttachedPeerCount = 2
                                }
                            ]
                        }
                    ]
                };
            });
        using (provider)
        {
            var command = provider.GetRequiredService<RootCommand>();
            var result = command.Parse("terminal ps");
            var exitCode = await result.InvokeAsync().DefaultTimeout();

            Assert.Equal(CliExitCodes.Success, exitCode);
        }
    }

    [Fact]
    public async Task TerminalPsCommand_JsonFormat_WhenEmpty_EmitsEmptyArray()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        // Capture stdout so we can verify the actual JSON contract — exit code
        // alone passes vacuously even if no JSON was written, the formatter
        // silently fell back to the text table, or the output isn't valid JSON.
        // DisableAnsi keeps Spectre.Console from injecting escape codes into
        // the captured stream.
        var capturedOutput = new TestOutputTextWriter(outputHelper);
        var (provider, _) = CreateProviderWithBackchannel(
            workspace,
            backchannel =>
            {
                backchannel.ListTerminalsResponse = new ListTerminalsResponse
                {
                    ResourceTerminals = [],
                    AppHostTerminals = []
                };
            },
            options =>
            {
                options.OutputTextWriter = capturedOutput;
                options.DisableAnsi = true;
            });
        using (provider)
        {
            var command = provider.GetRequiredService<RootCommand>();
            var result = command.Parse("terminal ps --format json");
            var exitCode = await result.InvokeAsync().DefaultTimeout();

            Assert.Equal(CliExitCodes.Success, exitCode);

            // EmitJson is the only producer of stdout in this code path, so the
            // captured output is the serialised JSON document. Trim trailing
            // newlines added by DisplayRawText / the writer.
            var stdout = string.Join("\n", capturedOutput.Logs).Trim();
            Assert.Equal("[]", stdout);

            // Belt-and-braces: prove it parses as valid JSON and round-trips
            // to an empty TerminalPsJsonEntry collection.
            var parsed = JsonSerializer.Deserialize(stdout, TerminalPsJsonContext.Default.ListTerminalPsJsonEntry);
            Assert.NotNull(parsed);
            Assert.Empty(parsed);
        }
    }

    [Fact]
    public async Task TerminalPsCommand_JsonFormat_Verbose_WhenPopulated_RoundTripsContract()
    {
        // Locks down the public --format json --verbose schema (TerminalPsJsonEntry /
        // TerminalPsJsonReplica / TerminalPsJsonPeer). Scripts piping `aspire terminal
        // ps --format json` to jq depend on field names + casing + verbose-only Peers
        // visibility staying stable; any rename, drop, or accidental verbosity
        // regression here breaks consumers silently.
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var capturedOutput = new TestOutputTextWriter(outputHelper);

        // Two-resource shape covers the interesting matrix:
        //   - resource A: reachable host, two replicas, second replica has peers.
        //   - resource B: unreachable host (degraded), Replicas still populated
        //                 with AppHost-known shape (per #6 fix).
        var (provider, _) = CreateProviderWithBackchannel(
            workspace,
            backchannel =>
            {
                backchannel.ListTerminalsResponse = new ListTerminalsResponse
                {
                    AppHostTerminals = [],
                    ResourceTerminals =
                    [
                        new TerminalSummary
                        {
                            ResourceName = "frontend",
                            DisplayName = "Frontend",
                            ConfiguredColumns = 120,
                            ConfiguredRows = 30,
                            IsHostReachable = true,
                            Replicas =
                            [
                                new TerminalReplicaInfo
                                {
                                    ReplicaIndex = 0,
                                    Label = "frontend-0",
                                    ConsumerUdsPath = "/tmp/frontend-0.host.sock",
                                    IsAlive = true,
                                    ExitCode = null,
                                    ProducerConnected = true,
                                    RestartCount = 0,
                                    CurrentColumns = 130,
                                    CurrentRows = 32,
                                    AttachedPeerCount = 0,
                                    Peers = Array.Empty<TerminalPeerInfo>(),
                                },
                                new TerminalReplicaInfo
                                {
                                    ReplicaIndex = 1,
                                    Label = "frontend-1",
                                    ConsumerUdsPath = "/tmp/frontend-1.host.sock",
                                    IsAlive = true,
                                    ExitCode = null,
                                    ProducerConnected = true,
                                    RestartCount = 2,
                                    CurrentColumns = 200,
                                    CurrentRows = 50,
                                    AttachedPeerCount = 2,
                                    Peers =
                                    [
                                        new TerminalPeerInfo { PeerId = "peer-a", DisplayName = "aspire-cli:1234" },
                                        new TerminalPeerInfo { PeerId = "peer-b", DisplayName = null },
                                    ],
                                }
                            ]
                        },
                        new TerminalSummary
                        {
                            ResourceName = "backend",
                            DisplayName = "Backend",
                            ConfiguredColumns = 100,
                            ConfiguredRows = 24,
                            IsHostReachable = false,
                            Replicas =
                            [
                                new TerminalReplicaInfo
                                {
                                    ReplicaIndex = 0,
                                    Label = "backend-0",
                                    ConsumerUdsPath = "/tmp/backend-0.host.sock",
                                    IsAlive = false,
                                    ExitCode = null,
                                    ProducerConnected = false,
                                    RestartCount = 0,
                                    CurrentColumns = null,
                                    CurrentRows = null,
                                    AttachedPeerCount = null,
                                    Peers = null,
                                }
                            ]
                        }
                    ]
                };
            },
            options =>
            {
                options.OutputTextWriter = capturedOutput;
                options.DisableAnsi = true;
            });

        using (provider)
        {
            var command = provider.GetRequiredService<RootCommand>();
            var result = command.Parse("terminal ps --format json --verbose");
            var exitCode = await result.InvokeAsync().DefaultTimeout();

            Assert.Equal(CliExitCodes.Success, exitCode);

            var stdout = string.Join("\n", capturedOutput.Logs).Trim();
            var entries = JsonSerializer.Deserialize(stdout, TerminalPsJsonContext.Default.ListTerminalPsJsonEntry);
            Assert.NotNull(entries);
            Assert.Equal(2, entries.Count);

            var frontend = entries[0];
            Assert.Equal("frontend", frontend.ResourceName);
            Assert.Equal("Frontend", frontend.DisplayName);
            Assert.Equal(120, frontend.ConfiguredColumns);
            Assert.Equal(30, frontend.ConfiguredRows);
            Assert.True(frontend.IsHostReachable);
            Assert.Equal("resource", frontend.Owner);
            Assert.NotNull(frontend.Replicas);
            Assert.Equal(2, frontend.Replicas.Length);

            var replica0 = frontend.Replicas[0];
            Assert.Equal(0, replica0.ReplicaIndex);
            Assert.True(replica0.IsAlive);
            Assert.True(replica0.ProducerConnected);
            Assert.Equal(0, replica0.RestartCount);
            Assert.Equal(130, replica0.CurrentColumns);
            Assert.Equal(32, replica0.CurrentRows);
            Assert.Equal(0, replica0.AttachedPeerCount);
            // Peers should be present (empty array) under --verbose. We accept
            // either null or empty here because the JSON DTO omits empty arrays
            // via JsonIgnoreCondition.WhenWritingNull only for null — empty
            // arrays still serialise as `[]`.
            Assert.NotNull(replica0.Peers);
            Assert.Empty(replica0.Peers);

            var replica1 = frontend.Replicas[1];
            Assert.Equal(1, replica1.ReplicaIndex);
            Assert.Equal(2, replica1.RestartCount);
            Assert.Equal(200, replica1.CurrentColumns);
            Assert.Equal(50, replica1.CurrentRows);
            Assert.Equal(2, replica1.AttachedPeerCount);
            Assert.NotNull(replica1.Peers);
            Assert.Equal(2, replica1.Peers.Length);
            Assert.Equal("peer-a", replica1.Peers[0].PeerId);
            Assert.Equal("aspire-cli:1234", replica1.Peers[0].DisplayName);
            Assert.Equal("peer-b", replica1.Peers[1].PeerId);
            Assert.Null(replica1.Peers[1].DisplayName);

            var backend = entries[1];
            Assert.Equal("backend", backend.ResourceName);
            Assert.False(backend.IsHostReachable);
            // Per #6 fix: degraded shape still surfaces Replicas so operators
            // can diagnose which replicas the AppHost expected.
            Assert.NotNull(backend.Replicas);
            Assert.Single(backend.Replicas);
            Assert.False(backend.Replicas[0].IsAlive);
            Assert.Null(backend.Replicas[0].CurrentColumns);
            Assert.Null(backend.Replicas[0].AttachedPeerCount);

            // Verify camelCase field names are present in the raw output
            // (JsonNamingPolicy.CamelCase is part of the contract — a script
            // doing `jq '.[0].resourceName'` must keep working).
            Assert.Contains("\"resourceName\"", stdout);
            Assert.Contains("\"isHostReachable\"", stdout);
            Assert.Contains("\"replicas\"", stdout);
            Assert.Contains("\"peers\"", stdout);
        }
    }

    [Fact]
    public async Task TerminalPsCommand_ListsAppHostTerminalsAlongsideResourceTerminals()
    {
        // `terminal ps` answers "what terminals exist", which includes the ones the AppHost owns: dock tabs,
        // terminals being shown in an interaction dialog, and automation-only sessions. Listing only resource
        // terminals would hide every terminal a command opened.
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var capturedOutput = new TestOutputTextWriter(outputHelper);

        var (provider, _) = CreateProviderWithBackchannel(
            workspace,
            backchannel =>
            {
                backchannel.ListTerminalsResponse = new ListTerminalsResponse
                {
                    ResourceTerminals = [],
                    AppHostTerminals =
                    [
                        new AppHostTerminalSummary
                        {
                            TerminalId = "abc123",
                            Title = "Azure login",
                            Placement = "Dialog",
                        },
                        new AppHostTerminalSummary
                        {
                            TerminalId = "def456",
                            Title = "Build output",
                            Placement = "Dock",
                        }
                    ]
                };
            },
            options =>
            {
                options.OutputTextWriter = capturedOutput;
                options.DisableAnsi = true;
            });

        using (provider)
        {
            var command = provider.GetRequiredService<RootCommand>();
            var result = command.Parse("terminal ps --format json");
            var exitCode = await result.InvokeAsync().DefaultTimeout();

            Assert.Equal(CliExitCodes.Success, exitCode);

            var stdout = string.Join("\n", capturedOutput.Logs).Trim();
            var entries = JsonSerializer.Deserialize(stdout, TerminalPsJsonContext.Default.ListTerminalPsJsonEntry);

            Assert.NotNull(entries);
            Assert.Equal(2, entries.Count);
            Assert.All(entries, e => Assert.Equal("apphost", e.Owner));

            var dialog = entries[0];
            Assert.Equal("abc123", dialog.TerminalId);
            Assert.Equal("Azure login", dialog.DisplayName);
            Assert.Equal("Dialog", dialog.Placement);

            // The resource-shaped members describe replicas and terminal hosts, neither of which an AppHost
            // terminal has. They must be omitted rather than emitted as nulls a script would have to filter.
            Assert.Null(dialog.ResourceName);
            Assert.Null(dialog.Replicas);
            Assert.DoesNotContain("\"replicas\"", stdout);
        }
    }

    [Fact]
    public async Task TerminalPsCommand_WhenNoAppHostTerminals_StillListsResourceTerminals()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var capturedOutput = new TestOutputTextWriter(outputHelper);

        var (provider, _) = CreateProviderWithBackchannel(
            workspace,
            backchannel =>
            {
                backchannel.ListTerminalsResponse = new ListTerminalsResponse
                {
                    ResourceTerminals =
                    [
                        new TerminalSummary
                        {
                            ResourceName = "frontend",
                            DisplayName = "Frontend",
                            ConfiguredColumns = 120,
                            ConfiguredRows = 30,
                            IsHostReachable = true,
                            Replicas =
                            [
                                new TerminalReplicaInfo
                                {
                                    ReplicaIndex = 0,
                                    Label = "frontend-0",
                                    ConsumerUdsPath = "/tmp/frontend-0.host.sock",
                                    IsAlive = true,
                                    ProducerConnected = true,
                                    RestartCount = 0,
                                }
                            ]
                        }
                    ],
                    AppHostTerminals = [],
                };
            },
            options =>
            {
                options.OutputTextWriter = capturedOutput;
                options.DisableAnsi = true;
            });

        using (provider)
        {
            var command = provider.GetRequiredService<RootCommand>();
            var result = command.Parse("terminal ps --format json");
            var exitCode = await result.InvokeAsync().DefaultTimeout();

            Assert.Equal(CliExitCodes.Success, exitCode);

            var stdout = string.Join("\n", capturedOutput.Logs).Trim();
            var entries = JsonSerializer.Deserialize(stdout, TerminalPsJsonContext.Default.ListTerminalPsJsonEntry);

            Assert.NotNull(entries);
            var entry = Assert.Single(entries);
            Assert.Equal("resource", entry.Owner);
            Assert.Equal("frontend", entry.ResourceName);
        }
    }

    [Fact]
    public async Task TerminalPsCommand_WhenNoTerminalsOfEitherKind_ReportsEmpty()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var capturedOutput = new TestOutputTextWriter(outputHelper);

        var (provider, _) = CreateProviderWithBackchannel(
            workspace,
            backchannel =>
            {
                backchannel.ListTerminalsResponse = new ListTerminalsResponse
                {
                    ResourceTerminals = [],
                    AppHostTerminals = [],
                };
            },
            options =>
            {
                options.OutputTextWriter = capturedOutput;
                options.DisableAnsi = true;
            });

        using (provider)
        {
            var command = provider.GetRequiredService<RootCommand>();
            var result = command.Parse("terminal ps --format json");
            var exitCode = await result.InvokeAsync().DefaultTimeout();

            Assert.Equal(CliExitCodes.Success, exitCode);
            Assert.Equal("[]", string.Join("\n", capturedOutput.Logs).Trim());
        }
    }

    private (ServiceProvider Provider, TestAppHostAuxiliaryBackchannel Backchannel) CreateProviderWithBackchannel(
        TemporaryWorkspace workspace,
        Action<TestAppHostAuxiliaryBackchannel> configure,
        Action<CliServiceCollectionTestOptions>? configureOptions = null)
        => TerminalCommandTestServices.CreateProvider(workspace, outputHelper, configure, configureOptions);

    private static ResourceSnapshot CreateSnapshot(string name, string? displayName = null)
    {
        return new ResourceSnapshot
        {
            Name = name,
            DisplayName = displayName,
            ResourceType = "Project",
            State = "Running"
        };
    }

    /// <summary>
    /// Wraps an inner backchannel and captures the resource name passed to
    /// <see cref="IAppHostAuxiliaryBackchannel.GetTerminalInfoAsync"/>. All other calls
    /// delegate to the inner instance.
    /// </summary>
    private sealed class CapturingTerminalAppHostBackchannel : IAppHostAuxiliaryBackchannel
    {
        private readonly TestAppHostAuxiliaryBackchannel _inner;
        private readonly Action<string> _onGetTerminalInfo;

        public CapturingTerminalAppHostBackchannel(TestAppHostAuxiliaryBackchannel inner, Action<string> onGetTerminalInfo)
        {
            _inner = inner;
            _onGetTerminalInfo = onGetTerminalInfo;
        }

        public IAppHostSocket Socket => _inner.Socket;
        public string SocketPath => _inner.SocketPath;
        public AppHostInformation? AppHostInfo => _inner.AppHostInfo;
        public bool IsInScope => _inner.IsInScope;
        public DateTimeOffset ConnectedAt => _inner.ConnectedAt;
        public bool SupportsV2 => _inner.SupportsV2;
        public bool SupportsV3 => _inner.SupportsV3;
        public bool SupportsTerminalsV1 => _inner.SupportsTerminalsV1;
        public bool SupportsResourceSnapshotVersionsV1 => _inner.SupportsResourceSnapshotVersionsV1;
        public bool SupportsResourceCommandFilesV1 => _inner.SupportsResourceCommandFilesV1;
        public long? MaxResourceCommandFileUploadSize => _inner.MaxResourceCommandFileUploadSize;

        public Task<GetTerminalInfoResponse> GetTerminalInfoAsync(string resourceName, CancellationToken cancellationToken = default)
        {
            _onGetTerminalInfo(resourceName);
            return _inner.GetTerminalInfoAsync(resourceName, cancellationToken);
        }

        public Task<ListTerminalsResponse> ListTerminalsAsync(CancellationToken cancellationToken = default)
        {
            return _inner.ListTerminalsAsync(cancellationToken);
        }

        public Task<global::Aspire.Cli.Backchannel.DashboardUrlsState?> GetDashboardUrlsAsync(CancellationToken cancellationToken = default)
            => _inner.GetDashboardUrlsAsync(cancellationToken);
        public Task<List<ResourceSnapshot>> GetResourceSnapshotsAsync(bool includeHidden, CancellationToken cancellationToken = default)
            => _inner.GetResourceSnapshotsAsync(includeHidden, cancellationToken);
        public IAsyncEnumerable<ResourceSnapshot> WatchResourceSnapshotsAsync(bool includeHidden, CancellationToken cancellationToken = default)
            => _inner.WatchResourceSnapshotsAsync(includeHidden, cancellationToken);
        public IAsyncEnumerable<ResourceLogLine> GetResourceLogsAsync(string? resourceName = null, bool follow = false, CancellationToken cancellationToken = default)
            => _inner.GetResourceLogsAsync(resourceName, follow, cancellationToken);
        public Task<bool> StopAppHostAsync(CancellationToken cancellationToken = default)
            => _inner.StopAppHostAsync(cancellationToken);
        public bool SupportsStopResourceCleanupV1 => _inner.SupportsStopResourceCleanupV1;
        public bool SupportsConsoleLogSnapshotsV1 => _inner.SupportsConsoleLogSnapshotsV1;

        public bool SendsConsoleLogsInOrder => _inner.SendsConsoleLogsInOrder;
        public Task<bool> StopAppHostAndWaitForResourceCleanupAsync(CancellationToken cancellationToken = default)
            => _inner.StopAppHostAndWaitForResourceCleanupAsync(cancellationToken);
        public Task<ExecuteResourceCommandResponse> ExecuteResourceCommandAsync(string resourceName, string commandName, ExecuteResourceCommandOptions? options = null, CancellationToken cancellationToken = default)
            => _inner.ExecuteResourceCommandAsync(resourceName, commandName, options, cancellationToken);
        public Task<WaitForResourceResponse> WaitForResourceAsync(string resourceName, string status, int timeoutSeconds, CancellationToken cancellationToken = default)
            => _inner.WaitForResourceAsync(resourceName, status, timeoutSeconds, cancellationToken);
        public Task<global::ModelContextProtocol.Protocol.CallToolResult> CallResourceMcpToolAsync(string resourceName, string toolName, IReadOnlyDictionary<string, global::System.Text.Json.JsonElement>? arguments, CancellationToken cancellationToken = default)
            => _inner.CallResourceMcpToolAsync(resourceName, toolName, arguments, cancellationToken);
        public Task<GetDashboardInfoResponse?> GetDashboardInfoV2Async(CancellationToken cancellationToken = default)
            => _inner.GetDashboardInfoV2Async(cancellationToken);

        public Task<GetAppHostInfoResponse?> GetAppHostInfoV2Async(CancellationToken cancellationToken = default)
            => _inner.GetAppHostInfoV2Async(cancellationToken);

        public Task<WaitForAppHostReadyResponse?> WaitForAppHostReadyAsync(CancellationToken cancellationToken = default)
            => _inner.WaitForAppHostReadyAsync(cancellationToken);

        public Task<bool> WaitForResourcesInitializedAsync(CancellationToken cancellationToken = default)
            => _inner.WaitForResourcesInitializedAsync(cancellationToken);

        public IAsyncEnumerable<ResourceLogLine> GetConsoleLogsAsync(GetConsoleLogsRequest request, CancellationToken cancellationToken = default)
            => _inner.GetConsoleLogsAsync(request, cancellationToken);

        public IAsyncEnumerable<ResourceLogBatch> GetConsoleLogBatchesAsync(GetConsoleLogsRequest request, CancellationToken cancellationToken = default)
            => _inner.GetConsoleLogBatchesAsync(request, cancellationToken);

        public void Dispose() => _inner.Dispose();
    }
}
