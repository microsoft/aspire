// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using Aspire.Cli.Interaction;
using Aspire.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Cli.Tests.Interaction;

public class DetachedStartupStatusTests(ITestOutputHelper outputHelper)
{
    private static readonly UTF8Encoding s_utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    [Fact]
    public async Task Forwarder_ReplaysWriterStatusesUntilLauncherSetsStatus()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var temporaryStorage = new PrivateTemporaryStorage(workspace.Path, new ConfigurationBuilder().Build());
        var forwarded = new List<string>();
        await using var forwarder = new DetachedStartupStatusForwarder(temporaryStorage, forwarded.Add, NullLogger.Instance);
        var path = Assert.IsType<string>(forwarder.StatusFilePath);
        var writer = new DetachedStartupStatusWriter(path, NullLogger.Instance);

        writer.Write("Restoring and building AppHost...");
        writer.Write("Restoring and building AppHost...");
        writer.Write("Starting dashboard...\r\nplease wait");
        forwarder.ForwardNewStatuses();

        writer.Write("Connecting to AppHost...");
        forwarder.SetStatus("Waiting for AppHost to be ready...");
        forwarder.ForwardNewStatuses();

        Assert.Equal(
            ["Restoring and building AppHost...", "Starting dashboard... please wait", "Waiting for AppHost to be ready..."],
            forwarded);
    }

    [Fact]
    public async Task Forwarder_WaitsForLineTerminatorBeforeForwarding()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var temporaryStorage = new PrivateTemporaryStorage(workspace.Path, new ConfigurationBuilder().Build());
        var forwarded = new List<string>();
        await using var forwarder = new DetachedStartupStatusForwarder(temporaryStorage, forwarded.Add, NullLogger.Instance);
        var path = Assert.IsType<string>(forwarder.StatusFilePath);

        await File.AppendAllTextAsync(path, "Installing npm", s_utf8NoBom);
        forwarder.ForwardNewStatuses();
        Assert.Empty(forwarded);

        await File.AppendAllTextAsync(path, " packages...\n", s_utf8NoBom);
        forwarder.ForwardNewStatuses();
        Assert.Equal(["Installing npm packages..."], forwarded);
    }

    [Fact]
    public async Task Writer_DoesNotRecreateFileAfterForwarderDeletesIt()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var temporaryStorage = new PrivateTemporaryStorage(workspace.Path, new ConfigurationBuilder().Build());
        var forwarder = new DetachedStartupStatusForwarder(temporaryStorage, _ => { }, NullLogger.Instance);
        var path = Assert.IsType<string>(forwarder.StatusFilePath);
        var writer = new DetachedStartupStatusWriter(path, NullLogger.Instance);

        await forwarder.DisposeAsync();
        writer.Write("Connecting to AppHost...");

        Assert.False(File.Exists(path));
    }
}
