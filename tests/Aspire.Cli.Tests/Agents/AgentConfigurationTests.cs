// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Aspire.Cli.Agents;
using Aspire.Cli.Agents.AspireSkills;
using Aspire.Cli.Agents.ClaudeCode;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Cli.Tests.Agents;

public class AgentConfigurationTests(ITestOutputHelper output) : IDisposable
{
    private readonly AgentConfigurationTestContext _context = new(output);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParseObject_FileAndInlineInputsShareJsoncHandling(bool bom)
    {
        const string json = """{/* preserved */"nested":{"value":true,},"items":["one",],}""";
        var bytes = Encoding.UTF8.GetBytes(json);
        if (bom)
        {
            bytes = Encoding.UTF8.GetPreamble().Concat(bytes).ToArray();
        }

        var path = Path.Combine(_context.Project.FullName, "settings.json");
        await File.WriteAllBytesAsync(path, bytes).DefaultTimeout();

        var inline = AgentConfiguration.ParseObject(json);
        var file = AgentConfiguration.ReadObject(path);
        var edit = new AgentConfiguration();
        var tracked = await edit.ReadObjectForEditAsync(path, CancellationToken.None).DefaultTimeout();

        Assert.True(JsonNode.DeepEquals(inline, file));
        Assert.True(JsonNode.DeepEquals(inline, tracked));
        Assert.True((bool)inline["nested"]!["value"]!);
        Assert.Equal(["one"], inline["items"]!.AsArray().Select(value => (string)value!));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path).DefaultTimeout());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadObject_FileReadsPreserveUtf8Characters(bool bom)
    {
        const string json = "{/* JSONC */\"value\":\"caf\u00e9 \u4e16\u754c \ud83d\ude80\",}";
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: bom);
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(json)).ToArray();
        var path = Path.Combine(_context.Project.FullName, "settings.json");
        await File.WriteAllBytesAsync(path, bytes).DefaultTimeout();

        var file = AgentConfiguration.ReadObject(path);
        var edit = new AgentConfiguration();
        var tracked = await edit.ReadObjectForEditAsync(path, CancellationToken.None).DefaultTimeout();

        Assert.Equal("caf\u00e9 \u4e16\u754c \ud83d\ude80", file!["value"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(file, tracked));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path).DefaultTimeout());
    }

    [Theory]
    [InlineData(1200, false)]
    [InlineData(1200, true)]
    [InlineData(1201, false)]
    [InlineData(1201, true)]
    [InlineData(12000, false)]
    [InlineData(12000, true)]
    [InlineData(12001, false)]
    [InlineData(12001, true)]
    public async Task ReadObject_FileReadsRejectNonUtf8Encodings(int codePage, bool bom)
    {
        var encoding = Encoding.GetEncoding(codePage);
        var content = encoding.GetBytes("{\"value\":\"caf\u00e9\"}");
        var bytes = bom ? encoding.GetPreamble().Concat(content).ToArray() : content;
        var path = Path.Combine(_context.Project.FullName, "settings.json");
        await File.WriteAllBytesAsync(path, bytes).DefaultTimeout();

        var fileError = Assert.Throws<InvalidOperationException>(() =>
            AgentConfiguration.ReadObject(path));
        var edit = new AgentConfiguration();
        var trackedError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            edit.ReadObjectForEditAsync(path, CancellationToken.None)).DefaultTimeout();

        Assert.IsAssignableFrom<JsonException>(fileError.InnerException);
        Assert.IsAssignableFrom<JsonException>(trackedError.InnerException);
        Assert.StartsWith($"{path}: ", fileError.Message);
        Assert.StartsWith($"{path}: ", trackedError.Message);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path).DefaultTimeout());
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"duplicate":1,"duplicate":2}""")]
    [InlineData("""{"nested":{"duplicate":1,"duplicate":2}}""")]
    [InlineData("""{"items":[{"duplicate":1,"duplicate":2}]}""")]
    [InlineData("""{"skills":{"urls":[],"urls":[]}}""")]
    public async Task ParseObject_FileAndInlineInputsRejectAmbiguousObjectsAtTheBoundary(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var path = Path.Combine(_context.Project.FullName, "settings.json");
        await File.WriteAllBytesAsync(path, bytes).DefaultTimeout();

        Exception inline = json switch
        {
            "null" => Assert.Throws<ArgumentNullException>(() => AgentConfiguration.ParseObject(json)),
            "[]" => Assert.Throws<InvalidOperationException>(() => AgentConfiguration.ParseObject(json)),
            _ => Assert.ThrowsAny<JsonException>(() => AgentConfiguration.ParseObject(json))
        };
        var file = Assert.Throws<InvalidOperationException>(() =>
            AgentConfiguration.ReadObject(path));
        var edit = new AgentConfiguration();
        var tracked = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            edit.ReadObjectForEditAsync(path, CancellationToken.None)).DefaultTimeout();

        Assert.Equal($"{path}: {inline.Message}", file.Message);
        Assert.Equal(inline.GetType(), file.InnerException?.GetType());
        Assert.Equal(file.Message, tracked.Message);
        Assert.Equal(inline.GetType(), tracked.InnerException?.GetType());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path).DefaultTimeout());
    }

    [Fact]
    public async Task ReadOperations_DoNotCreateMissingDirectories()
    {
        var directory = Path.Combine(_context.Project.FullName, "missing");
        var path = Path.Combine(directory, "settings.json");
        var edit = new AgentConfiguration();

        Assert.Null(AgentConfiguration.ReadObject(path));
        Assert.Empty(AgentConfiguration.EnumerateJsonFiles(directory));
        Assert.Null(await edit.ReadBytesForEditAsync(path, CancellationToken.None).DefaultTimeout());
        Assert.Empty(edit.GetJsonFilesForEdit(directory));

        Assert.False(Directory.Exists(directory));
        Assert.Empty(Directory.GetFiles(_context.Project.FullName, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publish_RequiresDestinationCapturedBySameEdit(bool existed)
    {
        var path = Path.Combine(_context.Project.FullName, "settings.json");
        if (existed)
        {
            await File.WriteAllTextAsync(path, "{}");
        }
        var otherEdit = new AgentConfiguration();
        await otherEdit.ReadBytesForEditAsync(path, CancellationToken.None).DefaultTimeout();
        var edit = new AgentConfiguration();

        await Assert.ThrowsAsync<IOException>(() =>
            edit.PublishAsync(path, new JsonObject(), CancellationToken.None)).DefaultTimeout();

        Assert.Equal(existed ? [path] : [], Directory.GetFiles(_context.Project.FullName));
        if (existed)
        {
            Assert.Equal("{}", await File.ReadAllTextAsync(path).DefaultTimeout());
        }
    }

    [Fact]
    public async Task ReadOnlyDiscovery_DoesNotReplaceCapturedInputs()
    {
        var path = Path.Combine(_context.Project.FullName, "settings.json");
        await File.WriteAllTextAsync(path, """{"value":"original"}""");
        var edit = new AgentConfiguration();
        await edit.ReadObjectForEditAsync(path, CancellationToken.None).DefaultTimeout();
        const string changed = """{"value":"external"}""";
        await File.WriteAllTextAsync(path, changed);

        var discovered = AgentConfiguration.ReadObject(path);
        var captured = await edit.ReadObjectForEditAsync(path, CancellationToken.None).DefaultTimeout();

        Assert.Equal("external", discovered!["value"]!.GetValue<string>());
        Assert.Equal("original", captured!["value"]!.GetValue<string>());
        await Assert.ThrowsAsync<IOException>(() =>
            edit.PublishAsync(path, new JsonObject(), CancellationToken.None)).DefaultTimeout();
        Assert.Equal(changed, await File.ReadAllTextAsync(path).DefaultTimeout());
        Assert.Equal([path], Directory.GetFiles(_context.Project.FullName));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemoteEdit_RefusesAChangedOrNewDestination(bool existed)
    {
        var path = _context.Copilot.GetIntegrationConfigPath(AgentConfigurationScope.Project, _context.Project);
        if (existed)
        {
            await AgentConfigurationTestContext.WriteAsync(path, "{}");
        }
        const string changed = """{"userEdit":true}""";
        var edit = new AgentConfiguration();
        var config = await edit.ReadObjectForEditAsync(path, CancellationToken.None) ?? new JsonObject();
        await _context.Copilot.UpdateIntegrationConfigAsync(
            config, _context.Project, AgentConfigurationScope.Project, edit, _context.Sources, CancellationToken.None);
        await AgentConfigurationTestContext.WriteAsync(path, changed);

        await Assert.ThrowsAsync<IOException>(() => edit.PublishAsync(path, config, CancellationToken.None)).DefaultTimeout();
        Assert.Equal(changed, await File.ReadAllTextAsync(path));
        Assert.Equal([path], Directory.GetFiles(_context.Project.FullName, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("claude")]
    [InlineData("opencode")]
    public async Task RemoteEdit_RefusesChangedInheritedSettings(string clientId)
    {
        var client = _context.Clients.Single(client => string.Equals(client.Id, clientId, StringComparisons.AgentClientId));
        var inherited = client.GetIntegrationConfigPath(AgentConfigurationScope.Global, _context.Project);
        await AgentConfigurationTestContext.WriteAsync(inherited, "{}");
        var path = client.GetIntegrationConfigPath(AgentConfigurationScope.Project, _context.Project);
        var edit = new AgentConfiguration();
        var config = await edit.ReadObjectForEditAsync(path, CancellationToken.None) ?? new JsonObject();
        await client.UpdateIntegrationConfigAsync(
            config, _context.Project, AgentConfigurationScope.Project, edit, _context.Sources, CancellationToken.None);
        const string changed = """{"userEdit":true}""";
        await AgentConfigurationTestContext.WriteAsync(inherited, changed);

        await Assert.ThrowsAsync<IOException>(() => edit.PublishAsync(path, config, CancellationToken.None)).DefaultTimeout();
        Assert.False(File.Exists(path));
        Assert.Equal(changed, await File.ReadAllTextAsync(inherited));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("added")]
    [InlineData("removed")]
    [InlineData("modified")]
    public async Task ClaudeEdit_RevalidatesManagedFragmentAbsenceMembershipAndContent(string change)
    {
        var directory = Path.Combine(_context.ClaudeManagedDirectory, "managed-settings.d");
        var fragment = Path.Combine(directory, "team.json");
        if (change != "directory")
        {
            Directory.CreateDirectory(directory);
        }
        if (change is "removed" or "modified")
        {
            await File.WriteAllTextAsync(fragment, "{}");
        }
        var path = _context.ClaudeCode.GetIntegrationConfigPath(AgentConfigurationScope.Project, _context.Project);
        var edit = new AgentConfiguration();
        var config = await edit.ReadObjectForEditAsync(path, CancellationToken.None) ?? new JsonObject();
        await _context.ClaudeCode.UpdateIntegrationConfigAsync(
            config, _context.Project, AgentConfigurationScope.Project, edit, _context.Sources, CancellationToken.None);
        if (change == "directory")
        {
            Directory.CreateDirectory(directory);
        }
        else if (change == "removed")
        {
            File.Delete(fragment);
        }
        else
        {
            await File.WriteAllTextAsync(fragment, """{"blockedMarketplaces":[]}""");
        }

        await Assert.ThrowsAsync<IOException>(() => edit.PublishAsync(path, config, CancellationToken.None)).DefaultTimeout();
        Assert.False(File.Exists(path));
        Assert.Empty(Directory.GetFiles(_context.Project.FullName, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ClaudeEdit_IgnoresNonSettingsFragmentChanges()
    {
        var directory = Path.Combine(_context.ClaudeManagedDirectory, "managed-settings.d");
        Directory.CreateDirectory(directory);
        var path = _context.ClaudeCode.GetIntegrationConfigPath(AgentConfigurationScope.Project, _context.Project);
        var edit = new AgentConfiguration();
        var config = await edit.ReadObjectForEditAsync(path, CancellationToken.None) ?? new JsonObject();
        await _context.ClaudeCode.UpdateIntegrationConfigAsync(
            config, _context.Project, AgentConfigurationScope.Project, edit, _context.Sources, CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(directory, ".ignored.json"), "{malformed");

        await edit.PublishAsync(path, config, CancellationToken.None).DefaultTimeout();

        Assert.True(JsonNode.DeepEquals(config, JsonNode.Parse(await File.ReadAllTextAsync(path))));
    }

    [Fact]
    public async Task RemoteAndMcpPublication_RejectsTheStaleCompetingWriter()
    {
        var path = _context.OpenCode.GetIntegrationConfigPath(AgentConfigurationScope.Global, _context.Project);
        await AgentConfigurationTestContext.WriteAsync(path, "{}");
        var remoteEdit = new AgentConfiguration();
        var remote = (await remoteEdit.ReadObjectForEditAsync(path, CancellationToken.None))!;
        await _context.OpenCode.UpdateIntegrationConfigAsync(
            remote, _context.Project, AgentConfigurationScope.Global, remoteEdit, _context.Sources, CancellationToken.None);
        var mcpEdit = new AgentConfiguration();
        var (mcp, mcpPath) = await _context.OpenCode.ReadMcpConfigAsync(
            path, _context.Project, AgentConfigurationScope.Global, mcpEdit, CancellationToken.None);
        _context.OpenCode.UpdateMcpConfig(mcp, mcpPath, configureServer: true, AgentConfigurationScope.Global);
        Task[] writes =
        [
            remoteEdit.PublishAsync(path, remote, CancellationToken.None),
            mcpEdit.PublishAsync(mcpPath, mcp, CancellationToken.None)
        ];
        var errors = await Task.WhenAll(writes.Select(write => Record.ExceptionAsync(() => write).AsTask())).DefaultTimeout();
        Assert.Single(errors, error => error is null);
        Assert.IsType<IOException>(Assert.Single(errors, error => error is not null));

        var published = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        Assert.NotEqual(published["skills"] is not null, published["mcp"] is not null);
        Assert.Equal([path], Directory.GetFiles(Path.GetDirectoryName(path)!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publication_RefusesExistingAndDanglingSymbolicLinks(bool dangling)
    {
        var path = Path.Combine(_context.Project.FullName, "settings.json");
        var target = Path.Combine(_context.Project.FullName, "linked.json");
        if (!dangling)
        {
            await File.WriteAllTextAsync(target, "{}");
        }
        TestSymlinkHelper.TryCreateSymlink(path, target, isDirectory: false);
        var edit = new AgentConfiguration();
        await edit.ReadBytesForEditAsync(path, CancellationToken.None);

        await Assert.ThrowsAsync<IOException>(() => edit.PublishAsync(
            path, new JsonObject(), CancellationToken.None)).DefaultTimeout();

        Assert.Equal(target, new FileInfo(path).LinkTarget);
        Assert.Equal(!dangling, File.Exists(target));
        if (!dangling)
        {
            Assert.Equal("{}", await File.ReadAllTextAsync(target));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publication_RefusesExistingAndDanglingSymbolicLinkLockSidecars(bool dangling)
    {
        var path = Path.Combine(_context.Project.FullName, "settings.json");
        var target = Path.Combine(_context.Project.FullName, "lock-target.json");
        if (!dangling)
        {
            await File.WriteAllTextAsync(target, "{}");
        }
        var lockPath = Path.Combine(_context.Project.FullName, $".{Path.GetFileName(path)}.aspire.lock");
        TestSymlinkHelper.TryCreateSymlink(lockPath, target, isDirectory: false);
        var edit = new AgentConfiguration();
        await edit.ReadBytesForEditAsync(path, CancellationToken.None);

        await Assert.ThrowsAsync<IOException>(() => edit.PublishAsync(
            path, new JsonObject(), CancellationToken.None)).DefaultTimeout();

        Assert.Equal(target, new FileInfo(lockPath).LinkTarget);
        Assert.Equal(!dangling, File.Exists(target));
        if (!dangling)
        {
            Assert.Equal("{}", await File.ReadAllTextAsync(target));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WindowsPublication_PreservesPrivateAclUnderAnInheritablePublicParent(bool publicationFails)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows ACL validation.");
            return;
        }
        var path = Path.Combine(_context.Project.FullName, "settings.json");
        var directory = _context.Project.GetAccessControl();
        directory.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Read,
            InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
        _context.Project.SetAccessControl(directory);
        await File.WriteAllTextAsync(path, """{"token":"original"}""");
        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(identity.User!);
        security.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
        var before = new FileInfo(path).GetAccessControl();
        var edit = new AgentConfiguration();
        await edit.ReadBytesForEditAsync(path, CancellationToken.None);
        // An open reader that does not share deletion forces ReplaceFile to fail after staging.
        using var reader = publicationFails ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
        var write = edit.PublishAsync(path, new JsonObject { ["token"] = "replacement" }, CancellationToken.None);
        if (publicationFails)
        {
            await Assert.ThrowsAsync<IOException>(() => write).DefaultTimeout();
        }
        else
        {
            await write.DefaultTimeout();
        }

        Assert.Equal(before.GetSecurityDescriptorSddlForm(AccessControlSections.Access | AccessControlSections.Owner | AccessControlSections.Group),
            new FileInfo(path).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access | AccessControlSections.Owner | AccessControlSections.Group));
        Assert.Equal(publicationFails ? "original" : "replacement",
            JsonNode.Parse(await File.ReadAllTextAsync(path))!["token"]!.GetValue<string>());
        Assert.Equal([path], Directory.GetFiles(_context.Project.FullName));
    }

    // Keep the basic rewrite case runnable on BusyBox installations without libacl.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnixPublication_UpdatesExistingPrivateFileWithSystemMetadataTools(bool parentAcl)
    {
        if (OperatingSystem.IsWindows() || parentAcl && !OperatingSystem.IsLinux())
        {
            Assert.Skip("Unix metadata tools validation.");
            return;
        }
        var path = Path.Combine(_context.Project.FullName, "settings.json");
        await File.WriteAllTextAsync(path, """{"token":"original"}""");
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        File.SetUnixFileMode(path, mode);
        string? acl = null;
        if (parentAcl)
        {
            TestPosixAcl.SetDefault(_context.Project.FullName, "user::rwx,user:65534:r-x,group::---,mask::r-x,other::---");
            acl = TestPosixAcl.Get(path);
        }
        var edit = new AgentConfiguration();
        await edit.ReadBytesForEditAsync(path, CancellationToken.None);

        await edit.PublishAsync(path, new JsonObject { ["token"] = "replacement" },
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(mode, File.GetUnixFileMode(path));
        if (parentAcl)
        {
            Assert.Equal(acl, TestPosixAcl.Get(path));
        }
        Assert.Equal("replacement", JsonNode.Parse(await File.ReadAllTextAsync(path))!["token"]!.GetValue<string>());
        Assert.Equal([path], Directory.GetFiles(_context.Project.FullName));
    }

    [Fact]
    public async Task LinuxPublication_PreservesAnExtendedAclRatherThanOnlyItsMode()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("Linux POSIX ACL validation.");
            return;
        }
        var path = Path.Combine(_context.Project.FullName, "settings.json");
        await File.WriteAllTextAsync(path, """{"token":"original"}""");
        // The group mode reports r-- through the mask, but the owning group has no access.
        TestPosixAcl.Set(path, "user::rw-,user:65534:r--,group::---,mask::r--,other::---");
        var before = TestPosixAcl.Get(path);
        var mode = File.GetUnixFileMode(path);
        var edit = new AgentConfiguration();
        await edit.ReadBytesForEditAsync(path, CancellationToken.None);

        await edit.PublishAsync(path, new JsonObject { ["token"] = "replacement" },
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(before, TestPosixAcl.Get(path));
        Assert.Equal(mode, File.GetUnixFileMode(path));
        Assert.Equal("replacement", JsonNode.Parse(await File.ReadAllTextAsync(path))!["token"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnixPublication_RefusesPermissionsChangedDuringStaging(bool accessAcl)
    {
        if (OperatingSystem.IsWindows() || accessAcl && !OperatingSystem.IsLinux())
        {
            Assert.Skip("Unix mode validation; extended ACL validation requires Linux.");
            return;
        }
        var path = Path.Combine(_context.Project.FullName, "settings.json");
        const string original = """{"token":"original"}""";
        await File.WriteAllTextAsync(path, original);
        if (accessAcl)
        {
            TestPosixAcl.Set(path, "user::rw-,user:65534:r--,group::---,mask::r--,other::---");
        }
        else
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
        var mode = File.GetUnixFileMode(path);
        const string restrictedAcl = "user::rw-,user:65534:---,group::---,mask::r--,other::---";
        string? expectedAcl = null;
        var converter = new InterceptingStringJsonConverter(() =>
        {
            if (OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException();
            }

            // Serialization runs after the writer has copied permissions into staging.
            if (accessAcl)
            {
                TestPosixAcl.Set(path, restrictedAcl);
                expectedAcl = TestPosixAcl.Get(path);
            }
            else
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        });
        // Use the writer's options so JsonNode retains this converter during serialization.
        var settings = new JsonObject
        {
            ["token"] = JsonValue.Create("replacement",
                JsonMetadataServices.CreateValueInfo<string>(JsonSourceGenerationContext.Default.Options, converter))
        };
        var edit = new AgentConfiguration();
        await edit.ReadBytesForEditAsync(path, CancellationToken.None);

        await Assert.ThrowsAsync<IOException>(() => edit.PublishAsync(
            path, settings, CancellationToken.None)).DefaultTimeout();

        Assert.Equal(original, await File.ReadAllTextAsync(path));
        if (accessAcl)
        {
            Assert.Equal(mode, File.GetUnixFileMode(path));
            Assert.Equal(expectedAcl, TestPosixAcl.Get(path));
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
        Assert.Equal([path], Directory.GetFiles(_context.Project.FullName));
    }

    [Fact]
    public async Task Copilot_RegistersOneSharedSourcePerScope()
    {
        IAgentClient[] clients = [_context.Copilot];

        var projectResults = await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Project, clients).DefaultTimeout();
        Assert.Equal(Path.Combine(_context.Project.FullName, ".github", "copilot", "settings.json"),
            Assert.Single(projectResults).TargetPath);
        Assert.Empty(_context.Home.EnumerateFileSystemInfos());
        var userResults = await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Global, clients).DefaultTimeout();
        var results = projectResults.Concat(userResults).ToArray();

        Assert.Equal(2, results.Length);
        Assert.All(results, result =>
        {
            Assert.Equal(AgentConfigurationStatus.Configured, result.Status);
            Assert.Equal(clients, result.Clients);
        });
        Assert.Equal(Path.Combine(_context.CopilotDirectory, "settings.json"), Assert.Single(userResults).TargetPath);
        var project = await File.ReadAllTextAsync(Path.Combine(_context.Project.FullName, ".github", "copilot", "settings.json")).DefaultTimeout();
        var user = await File.ReadAllTextAsync(Path.Combine(_context.CopilotDirectory, "settings.json")).DefaultTimeout();
        Assert.Equal(project, user);
        Assert.False(Directory.Exists(Path.Combine(_context.Project.FullName, ".vscode")));

        await Verify(project, "json");
    }

    [Fact]
    public async Task Claude_PreservesPinsPreferencesAndExistingBytes()
    {
        var userPath = Path.Combine(_context.ClaudeDirectory, "settings.json");
        const string existing = """
            {
              // Keep this comment on a semantic no-op.
              "permissions": { "deny": ["Bash(git push:*)"] },
              "autoUpdate": false,
              "extraKnownMarketplaces": {
                "aspire-skills": {
                  "source": { "source": "github", "repo": "microsoft/aspire-skills", "ref": "v0.0.3" },
                  "autoUpdate": false
                }
              },
              "enabledPlugins": { "aspire@aspire-skills": true },
            }
            """;
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(existing)).ToArray();
        Directory.CreateDirectory(_context.ClaudeDirectory);
        await File.WriteAllBytesAsync(userPath, bytes).DefaultTimeout();
        File.SetLastWriteTimeUtc(userPath, new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var timestamp = File.GetLastWriteTimeUtc(userPath);

        var results = await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Global, [_context.ClaudeCode]).DefaultTimeout();

        Assert.Equal(AgentConfigurationStatus.Unchanged, Assert.Single(results).Status);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(userPath).DefaultTimeout());
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(userPath));
        await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Project, [_context.ClaudeCode]).DefaultTimeout();
        var project = await File.ReadAllTextAsync(Path.Combine(_context.Project.FullName, ".claude", "settings.json")).DefaultTimeout();
        await Verify(project, "json");
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("claude")]
    public async Task Plugins_PreserveInheritedAutoUpdateOptOut(string clientId)
    {
        var client = _context.Clients.Single(client => client.Id == clientId);
        var userPath = client.GetIntegrationConfigPath(AgentConfigurationScope.Global, _context.Project);
        const string user = """{"extraKnownMarketplaces":{"aspire-skills":{"source":{"source":"github","repo":"microsoft/aspire-skills","ref":"release"},"autoUpdate":false}}}""";
        await AgentConfigurationTestContext.WriteAsync(userPath, user);

        var result = Assert.Single(await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Project, [client]));
        var path = client.GetIntegrationConfigPath(AgentConfigurationScope.Project, _context.Project);
        var marketplace = AgentConfiguration.ReadObject(path)!["extraKnownMarketplaces"]!["aspire-skills"]!;
        Assert.Equal(AgentConfigurationStatus.Configured, result.Status);
        Assert.False(marketplace["autoUpdate"]!.GetValue<bool>());
        Assert.Equal("release", marketplace["source"]!["ref"]!.GetValue<string>());
        Assert.Equal(user, await File.ReadAllTextAsync(userPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Plugins_ProjectAutoUpdateDoesNotDependOnClientOrder(bool claudeFirst)
    {
        // Copilot reads Claude's project settings but not Claude's user settings, so Claude's
        // opt-out must not reach Copilot through the file that Claude registration writes.
        await AgentConfigurationTestContext.WriteAsync(
            _context.ClaudeCode.GetIntegrationConfigPath(AgentConfigurationScope.Global, _context.Project),
            """{"extraKnownMarketplaces":{"aspire-skills":{"source":{"source":"github","repo":"microsoft/aspire-skills"},"autoUpdate":false}}}""");
        IAgentClient[] clients = claudeFirst ? [_context.ClaudeCode, _context.Copilot] : [_context.Copilot, _context.ClaudeCode];

        var results = await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Project, clients);

        Assert.Equal(clients.Select(GetTargetPath), results.Select(result => result.TargetPath));
        Assert.All(results, result => Assert.Equal(AgentConfigurationStatus.Configured, result.Status));
        Assert.True(ReadAutoUpdate(_context.Copilot));
        Assert.False(ReadAutoUpdate(_context.ClaudeCode));
        Assert.All(await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Project, clients),
            result => Assert.Equal(AgentConfigurationStatus.Unchanged, result.Status));

        string GetTargetPath(IAgentClient client)
            => Path.GetFullPath(client.GetIntegrationConfigPath(AgentConfigurationScope.Project, _context.Project));
        bool ReadAutoUpdate(IAgentClient client)
            => AgentConfiguration.ReadObject(GetTargetPath(client))!["extraKnownMarketplaces"]!["aspire-skills"]!["autoUpdate"]!.GetValue<bool>();
    }

    [Theory]
    [InlineData(null, null, null, false, false)]
    [InlineData("true", null, null, false, true)]
    [InlineData("true", "omit", null, false, false)]
    // The on-disk target counts at its own precedence, above user settings.
    [InlineData("true", null, "omit", false, false)]
    // An explicit false in any consulted settings file wins, even over a higher-priority opt-in.
    [InlineData("false", "true", null, true, false)]
    // An explicit preference in the target is never rewritten.
    [InlineData("false", null, "true", false, true)]
    public async Task Claude_CombinesSettingsAndMarketplaceCacheAutoUpdate(
        string? user, string? local, string? target, bool cachedAutoUpdate, bool expected)
    {
        await WriteCacheAsync(Path.Combine(_context.ClaudeDirectory, "plugins"), cachedAutoUpdate);
        await WriteMarketplaceAsync(_context.ClaudeCode.GetIntegrationConfigPath(AgentConfigurationScope.Global, _context.Project), user);
        await WriteMarketplaceAsync(Path.Combine(_context.Project.FullName, ".claude", "settings.local.json"), local);
        await WriteMarketplaceAsync(_context.ClaudeCode.GetIntegrationConfigPath(AgentConfigurationScope.Project, _context.Project), target);

        Assert.Equal(expected, await ConfigureClaudeProjectAsync());
    }

    [Theory]
    [InlineData("CLAUDE_CODE_PLUGIN_CACHE_DIR", "environment", "{home}/cache", "{home}/cache")]
    [InlineData("CLAUDE_CODE_PLUGIN_CACHE_DIR", "user", "{home}/cache", "{home}/cache")]
    [InlineData("CLAUDE_CODE_PLUGIN_CACHE_DIR", "managed", "{home}/cache", "{home}/cache")]
    // At global scope, the user settings file is the target, so registration reads its env from the pending edit.
    [InlineData("CLAUDE_CODE_PLUGIN_CACHE_DIR", "global", "{home}/cache", "{home}/cache")]
    [InlineData("CLAUDE_CODE_PLUGIN_CACHE_DIR", "project", "{home}/cache", "{claude}/plugins")]
    [InlineData("CLAUDE_CODE_PLUGIN_CACHE_DIR", "environment", "~/cache", "{home}/cache")]
    // The shared context uses a Windows environment, where Claude also expands "~\".
    [InlineData("CLAUDE_CODE_PLUGIN_CACHE_DIR", "user", @"~\cache", "{home}/cache")]
    [InlineData("CLAUDE_CODE_PLUGIN_CACHE_DIR", "managed", "~", "{home}")]
    [InlineData("CLAUDE_CODE_PLUGIN_CACHE_DIR", "environment", "", "{claude}/plugins")]
    [InlineData("CLAUDE_CONFIG_DIR", "environment", "{home}/claude", "{home}/claude/plugins")]
    [InlineData("CLAUDE_CONFIG_DIR", "user", "{home}/claude", "{home}/claude/plugins")]
    [InlineData("CLAUDE_CONFIG_DIR", "user", "", "{home}/.claude/plugins")]
    // Claude copies settings env values as written, so "~" is not expanded.
    [InlineData("CLAUDE_CONFIG_DIR", "user", "~/claude", "{project}/~/claude/plugins")]
    public async Task Claude_ResolvesMarketplaceCacheDirectory(string variable, string source, string value, string expected)
    {
        string Expand(string path) => path
            .Replace("{claude}", _context.ClaudeDirectory)
            .Replace("{home}", _context.Home.FullName)
            .Replace("{project}", _context.Project.FullName);
        value = Expand(value);
        if (source == "environment")
        {
            _context.SetVariable(variable, value);
        }
        else
        {
            await WriteEnvAsync(source switch
            {
                "user" or "global" => _context.ClaudeCode.GetIntegrationConfigPath(AgentConfigurationScope.Global, _context.Project),
                "managed" => Path.Combine(_context.ClaudeManagedDirectory, "managed-settings.json"),
                _ => _context.ClaudeCode.GetIntegrationConfigPath(AgentConfigurationScope.Project, _context.Project)
            }, new() { [variable] = value });
        }
        // Only the expected directory holds a cache, so reading any other location enables auto-update.
        await WriteCacheAsync(Expand(expected), false);

        Assert.False(await ConfigureClaudeAsync(_context.ClaudeCode,
            source == "global" ? AgentConfigurationScope.Global : AgentConfigurationScope.Project));
    }

    [Fact]
    public async Task Claude_UsesHighestPrioritySettingsPluginCacheOverride()
    {
        string Cache(string name) => Path.Combine(_context.Home.FullName, name);
        var fragments = Path.Combine(_context.ClaudeManagedDirectory, "managed-settings.d");
        _context.SetVariable("CLAUDE_CODE_PLUGIN_CACHE_DIR", Cache("environment"));
        await WriteEnvAsync(_context.ClaudeCode.GetIntegrationConfigPath(AgentConfigurationScope.Global, _context.Project),
            new() { ["CLAUDE_CODE_PLUGIN_CACHE_DIR"] = Cache("user") });
        await WriteEnvAsync(Path.Combine(_context.ClaudeManagedDirectory, "managed-settings.json"),
            new() { ["CLAUDE_CODE_PLUGIN_CACHE_DIR"] = Cache("managed") });
        // Fragments apply in sorted order, and a plugin cache override wins over CLAUDE_CONFIG_DIR.
        await WriteEnvAsync(Path.Combine(fragments, "z.json"),
            new() { ["CLAUDE_CODE_PLUGIN_CACHE_DIR"] = Cache("z"), ["CLAUDE_CONFIG_DIR"] = Cache("config") });
        await WriteEnvAsync(Path.Combine(fragments, "a.json"), new() { ["CLAUDE_CODE_PLUGIN_CACHE_DIR"] = Cache("a") });
        await WriteCacheAsync(Cache("z"), false);

        Assert.False(await ConfigureClaudeProjectAsync());
    }

    [Fact]
    public async Task Claude_ResolvesMarketplaceCacheDirectoryWithUnixRules()
    {
        var environment = TestEnvironment.CreateLinux(new Dictionary<string, string?> { ["CLAUDE_CODE_PLUGIN_CACHE_DIR"] = @"~\cache" });
        Assert.SkipWhen(Directory.Exists(AgentPath.GetManagedSettingsDirectory(_context.ExecutionContext, environment, "ClaudeCode", "claude-code")),
            "Host Claude managed settings would affect the result.");
        var client = new ClaudeCodeAgentClient(_context.ExecutionContext, environment, NullLogger<ClaudeCodeAgentClient>.Instance);
        var decoy = Path.Combine(_context.Home.FullName, "decoy");
        // On Unix, a lowercase settings name does not override the process variable, and "~\" is a
        // literal relative path rather than the home directory.
        await WriteEnvAsync(client.GetIntegrationConfigPath(AgentConfigurationScope.Global, _context.Project),
            new() { ["claude_code_plugin_cache_dir"] = decoy });
        await WriteCacheAsync(Path.Combine(_context.Project.FullName, @"~\cache"), false);
        await WriteCacheAsync(Path.Combine(_context.Home.FullName, "cache"), true);
        await WriteCacheAsync(decoy, true);

        Assert.False(await ConfigureClaudeAsync(client, AgentConfigurationScope.Project));
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("copilot")]
    [InlineData("copilot-first")]
    [InlineData("claude-first")]
    public async Task Claude_PreservesAliasesAndOptOutsForEachClientOrder(string clientOrder)
    {
        _context.SetVariable("COPILOT_HOME", _context.ClaudeDirectory);
        _context.Configuration["skillSources:team:repository"] = "example/team";
        _context.Configuration["skillSources:tools:repository"] = "example/tools";
        _context.Configuration["skillSources:docs:repository"] = "example/docs";
        var path = _context.ClaudeCode.GetIntegrationConfigPath(AgentConfigurationScope.Global, _context.Project);
        const string existing = """
            {
              "additionalMarketplaces": {
                "aspire-skills": {
                  "source": { "source": "github", "repo": "microsoft/aspire-skills", "ref": "release" },
                  "autoUpdate": false
                },
                "team": {
                  "source": { "source": "github", "repo": "example/team", "ref": "team-release", "sha": "abc" },
                  "autoUpdate": true,
                  "extra": "keep"
                },
                "tools": { "source": { "source": "github", "repo": "example/tools", "ref": "tools-release" } },
                "unrelated": { "source": { "source": "github", "repo": "example/other" }, "autoUpdate": false }
              }
            }
            """;
        await AgentConfigurationTestContext.WriteAsync(path, existing);
        var copilotManagedDirectory = AgentPath.GetManagedSettingsDirectory(
            _context.ExecutionContext, _context.Environment, "GitHubCopilot", "github-copilot");
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(copilotManagedDirectory, "managed-settings.json"), """
            {
              "extraKnownMarketplaces": {
                "team": { "source": { "source": "github", "repo": "example/team" }, "autoUpdate": false },
                "tools": { "source": { "source": "github", "repo": "example/tools" }, "autoUpdate": false }
              }
            }
            """);
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(_context.ClaudeDirectory, "plugins", "known_marketplaces.json"), """{"docs":{"autoUpdate":false}}""");
        IAgentClient[] clients = clientOrder switch
        {
            "copilot-first" => [_context.Copilot, _context.ClaudeCode],
            "claude-first" => [_context.ClaudeCode, _context.Copilot],
            "copilot" => [_context.Copilot],
            _ => [_context.ClaudeCode]
        };

        var result = Assert.Single(await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Global, clients));

        Assert.Equal(AgentConfigurationStatus.Configured, result.Status);
        var settings = AgentConfiguration.ReadObject(path)!;
        var aliases = settings["additionalMarketplaces"]!;
        var marketplaces = settings["extraKnownMarketplaces"]!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(existing)!["additionalMarketplaces"], aliases));
        // Explicit preferences and pins are copied from the alias map unchanged.
        string[] copied = ["aspire-skills", "team", "unrelated"];
        Assert.All(copied, name => Assert.True(JsonNode.DeepEquals(aliases[name], marketplaces[name]), name));
        // When Copilot runs, its managed settings opt tools out. When Claude runs, its cache opts docs out.
        Assert.Equal(clientOrder == "claude", marketplaces["tools"]!["autoUpdate"]!.GetValue<bool>());
        Assert.Equal("tools-release", marketplaces["tools"]!["source"]!["ref"]!.GetValue<string>());
        Assert.Equal(clientOrder == "copilot", marketplaces["docs"]!["autoUpdate"]!.GetValue<bool>());
        var repeated = Assert.Single(await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Global, clients));
        Assert.Equal(AgentConfigurationStatus.Unchanged, repeated.Status);
    }

    [Fact]
    public async Task Claude_UsesCanonicalMarketplacesWhenAliasAlsoExists()
    {
        var path = _context.ClaudeCode.GetIntegrationConfigPath(AgentConfigurationScope.Project, _context.Project);
        const string existing = """
            {
              "additionalMarketplaces": {
                "aspire-skills": { "source": { "source": "github", "repo": "other/repository" }, "autoUpdate": false },
                "unrelated": { "source": { "source": "github", "repo": "example/other" } }
              },
              "extraKnownMarketplaces": {
                "aspire-skills": { "source": { "source": "github", "repo": "microsoft/aspire-skills" }, "autoUpdate": true }
              }
            }
            """;
        await AgentConfigurationTestContext.WriteAsync(path, existing);

        var result = Assert.Single(await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Project, [_context.ClaudeCode]));

        Assert.Equal(AgentConfigurationStatus.Configured, result.Status);
        var settings = AgentConfiguration.ReadObject(path)!;
        Assert.True(settings["extraKnownMarketplaces"]!["aspire-skills"]!["autoUpdate"]!.GetValue<bool>());
        Assert.Null(settings["extraKnownMarketplaces"]!["unrelated"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(existing)!["additionalMarketplaces"], settings["additionalMarketplaces"]));
    }

    [Fact]
    public async Task Copilot_IgnoresMarketplaceAliasOutsideSharedClaudeTarget()
    {
        // The target is Claude's user settings file, but Copilot ignores the alias in its own managed settings.
        _context.SetVariable("COPILOT_HOME", _context.ClaudeDirectory);
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(AgentPath.GetManagedSettingsDirectory(
            _context.ExecutionContext, _context.Environment, "GitHubCopilot", "github-copilot"), "managed-settings.json"),
            """{"additionalMarketplaces":{"aspire-skills":{"source":{"source":"github","repo":"microsoft/aspire-skills"},"autoUpdate":false}}}""");

        var result = Assert.Single(await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Global, [_context.Copilot]));

        Assert.Equal(AgentConfigurationStatus.Configured, result.Status);
        Assert.True(AgentConfiguration.ReadObject(result.TargetPath)!["extraKnownMarketplaces"]!["aspire-skills"]!["autoUpdate"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedSettings_RejectConflictingMarketplaceAliasWithoutWriting(bool claudeFirst)
    {
        _context.SetVariable("COPILOT_HOME", _context.ClaudeDirectory);
        _context.Configuration["skillSources:team:repository"] = "example/team";
        var path = _context.ClaudeCode.GetIntegrationConfigPath(AgentConfigurationScope.Global, _context.Project);
        const string existing = """
            {
              "additionalMarketplaces": {
                "aspire-skills": { "source": { "source": "github", "repo": "microsoft/aspire-skills" } },
                "team": { "source": { "source": "github", "repo": "other/team" }, "autoUpdate": false }
              }
            }
            """;
        await AgentConfigurationTestContext.WriteAsync(path, existing);
        IAgentClient[] clients = claudeFirst
            ? [_context.ClaudeCode, _context.Copilot]
            : [_context.Copilot, _context.ClaudeCode];

        var result = Assert.Single(await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Global, clients));

        Assert.Equal(AgentConfigurationStatus.Failed, result.Status);
        Assert.Equal(existing, await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedSettings_KeepPendingAutoUpdateWhenCopyingClaudeAlias(bool claudeFirst)
    {
        _context.SetVariable("COPILOT_HOME", _context.ClaudeDirectory);
        var path = _context.ClaudeCode.GetIntegrationConfigPath(AgentConfigurationScope.Global, _context.Project);
        await AgentConfigurationTestContext.WriteAsync(path,
            """{"additionalMarketplaces":{"aspire-skills":{"source":{"source":"github","repo":"microsoft/aspire-skills"}}}}""");
        // A directory at the cache path cannot be read, so only Copilot adds the default.
        Directory.CreateDirectory(Path.Combine(_context.ClaudeDirectory, "plugins", "known_marketplaces.json"));
        IAgentClient[] clients = claudeFirst ? [_context.ClaudeCode, _context.Copilot] : [_context.Copilot, _context.ClaudeCode];

        var result = Assert.Single(await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Global, clients));

        Assert.Equal(AgentConfigurationStatus.Configured, result.Status);
        Assert.True(AgentConfiguration.ReadObject(path)!["extraKnownMarketplaces"]!["aspire-skills"]!["autoUpdate"]!.GetValue<bool>());
        Assert.Equal(AgentConfigurationStatus.Unchanged, Assert.Single(
            await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Global, clients)).Status);
    }

    [Theory]
    [InlineData("{broken", null)]
    [InlineData("[]", null)]
    // A directory at the cache path cannot be read.
    [InlineData(null, null)]
    [InlineData("""{"aspire-skills":{"autoUpdate":"false"}}""", true)]
    // An explicit settings preference still applies when the cache cannot be read.
    [InlineData(null, true, "true")]
    public async Task Claude_HandlesUnusableMarketplaceCache(string? known, bool? expected, string? user = null)
    {
        var knownPath = Path.Combine(_context.ClaudeDirectory, "plugins", "known_marketplaces.json");
        if (known is null)
        {
            Directory.CreateDirectory(knownPath);
        }
        else
        {
            await AgentConfigurationTestContext.WriteAsync(knownPath, known);
        }

        await WriteMarketplaceAsync(_context.ClaudeCode.GetIntegrationConfigPath(AgentConfigurationScope.Global, _context.Project), user);
        Assert.Equal(expected, await ConfigureClaudeProjectAsync());
        if (known is not null)
        {
            Assert.Equal(known, await File.ReadAllTextAsync(knownPath));
        }
        Assert.Equal(AgentConfigurationStatus.Unchanged, Assert.Single(
            await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Project, [_context.ClaudeCode])).Status);
    }

    [Theory]
    [InlineData("CLAUDE_CONFIG_DIR")]
    [InlineData("CLAUDE_CODE_PLUGIN_CACHE_DIR")]
    public async Task Claude_TreatsInvalidSettingsCacheDirectoryAsUnreadable(string variable)
    {
        // Settings env values are used as written, so a value that is not a valid path leaves the cache unreadable.
        await WriteEnvAsync(_context.ClaudeCode.GetIntegrationConfigPath(AgentConfigurationScope.Global, _context.Project),
            new() { [variable] = "\0" });

        Assert.Null(await ConfigureClaudeProjectAsync());
    }

    [Theory]
    [InlineData("copilot", "extraKnownMarketplaces")]
    [InlineData("claude", "extraKnownMarketplaces")]
    [InlineData("claude", AspireSkillsRemoteConfiguration.ClaudeMarketplaceAlias)]
    public async Task Plugins_RejectMalformedAutoUpdateWithoutWriting(string clientId, string marketplacesKey)
    {
        var client = _context.Clients.Single(client => client.Id == clientId);
        var path = client.GetIntegrationConfigPath(AgentConfigurationScope.Global, _context.Project);
        var existing = new JsonObject
        {
            [marketplacesKey] = JsonNode.Parse("""{"aspire-skills":{"source":{"source":"github","repo":"microsoft/aspire-skills"},"autoUpdate":"false"}}""")
        }.ToJsonString();
        await AgentConfigurationTestContext.WriteAsync(path, existing);

        var result = Assert.Single(await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Global, [client]));

        Assert.Equal(AgentConfigurationStatus.Failed, result.Status);
        Assert.Equal(AspireSkillsRemoteConfiguration.ExistingConfiguration($"{marketplacesKey}.aspire-skills.autoUpdate").Message, result.Message);
        Assert.Equal(existing, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task ClaudeEdit_AllowsConcurrentMarketplaceCacheChanges()
    {
        var knownPath = Path.Combine(_context.ClaudeDirectory, "plugins", "known_marketplaces.json");
        await AgentConfigurationTestContext.WriteAsync(knownPath, "{}");
        var path = _context.ClaudeCode.GetIntegrationConfigPath(AgentConfigurationScope.Project, _context.Project);
        var edit = new AgentConfiguration();
        var config = await edit.ReadObjectForEditAsync(path, CancellationToken.None) ?? new JsonObject();
        await _context.ClaudeCode.UpdateIntegrationConfigAsync(
            config, _context.Project, AgentConfigurationScope.Project, edit, _context.Sources, CancellationToken.None);
        // A running Claude session rewrites its cache, for example to record update times.
        await AgentConfigurationTestContext.WriteAsync(knownPath,
            """{"aspire-skills":{"autoUpdate":true,"lastUpdated":"2026-01-01T00:00:00Z"}}""");

        await edit.PublishAsync(path, config, CancellationToken.None);

        Assert.True(AgentConfiguration.ReadObject(path)!["extraKnownMarketplaces"]!["aspire-skills"]!["autoUpdate"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("claude", true, """{"enabledPlugins":{"aspire@aspire-skills":false}}""")]
    [InlineData("copilot", false, "{broken")]
    [InlineData("copilot", false, """{"extraKnownMarketplaces":[]}""")]
    [InlineData("copilot", false, """{"extraKnownMarketplaces":{"aspire-skills":null}}""")]
    [InlineData("copilot", false, """{"enabledPlugins":{"aspire@aspire-skills":"true"}}""")]
    [InlineData("copilot", false, """{"extraKnownMarketplaces":{"aspire-skills":{"source":{"source":"directory","path":"./private-marketplace"}}}}""")]
    [InlineData("claude", false, """{"additionalMarketplaces":{"aspire-skills":null}}""")]
    public async Task Plugins_RejectDisabledConflictingOrMalformedSettingsWithoutWriting(string clientId, bool local, string existing)
    {
        var client = _context.Clients.Single(client => string.Equals(client.Id, clientId, StringComparisons.AgentClientId));
        var path = local ? Path.Combine(_context.Project.FullName, ".claude", "settings.local.json")
            : client.GetIntegrationConfigPath(AgentConfigurationScope.Global, _context.Project);
        await AgentConfigurationTestContext.WriteAsync(path, existing).DefaultTimeout();

        var results = await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Project, [client]).DefaultTimeout();

        Assert.Equal(AgentConfigurationStatus.Failed, Assert.Single(results).Status);
        Assert.Equal(existing, await File.ReadAllTextAsync(path).DefaultTimeout());
        Assert.Equal(local ? [path] : Array.Empty<string>(),
            Directory.EnumerateFiles(_context.Project.FullName, "*", SearchOption.AllDirectories));
        Assert.False(File.Exists(client.GetIntegrationConfigPath(AgentConfigurationScope.Project, _context.Project)));
    }

    [Theory]
    [InlineData("copilot", false)]
    [InlineData("copilot", true)]
    [InlineData("claude", false)]
    [InlineData("claude", true)]
    public async Task Plugins_ProjectRegistrationOverridesUserDisable(string clientId, bool existingTarget)
    {
        var client = _context.Clients.Single(client => string.Equals(client.Id, clientId, StringComparisons.AgentClientId));
        var userPath = client.GetIntegrationConfigPath(AgentConfigurationScope.Global, _context.Project);
        var target = client.GetIntegrationConfigPath(AgentConfigurationScope.Project, _context.Project);
        const string user = """{"enabledPlugins":{"aspire@aspire-skills":false,"other@marketplace":true},"autoUpdate":false}""";
        await AgentConfigurationTestContext.WriteAsync(userPath, user).DefaultTimeout();
        if (existingTarget)
        {
            await AgentConfigurationTestContext.WriteAsync(target, """{"enabledPlugins":{"aspire@aspire-skills":true},"model":"preserved"}""").DefaultTimeout();
        }

        var results = await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Project, [client]).DefaultTimeout();

        Assert.Equal(AgentConfigurationStatus.Configured, Assert.Single(results).Status);
        Assert.Equal(user, await File.ReadAllTextAsync(userPath).DefaultTimeout());
        var project = JsonNode.Parse(await File.ReadAllTextAsync(target).DefaultTimeout())!;
        Assert.True(project["enabledPlugins"]!["aspire@aspire-skills"]!.GetValue<bool>());
        if (existingTarget)
        {
            Assert.Equal("preserved", project["model"]!.GetValue<string>());
        }
        Assert.True(client.HasIntegrationRegistration(_context.Project, AgentConfigurationScope.Project, _context.Sources));
    }

    [Theory]
    [InlineData("copilot", ".github/copilot/settings.local.json")]
    [InlineData("claude", ".claude/settings.local.json")]
    public async Task Plugins_ProjectRegistrationRejectsHigherPriorityDisable(string clientId, string overridePath)
    {
        var client = _context.Clients.Single(client => string.Equals(client.Id, clientId, StringComparisons.AgentClientId));
        var target = client.GetIntegrationConfigPath(AgentConfigurationScope.Project, _context.Project);
        var higher = Path.Combine(_context.Project.FullName, overridePath);
        const string disabled = """{"enabledPlugins":{"aspire@aspire-skills":false}}""";
        const string existing = """{"enabledPlugins":{"aspire@aspire-skills":true},"model":"preserved"}""";
        await AgentConfigurationTestContext.WriteAsync(target, existing).DefaultTimeout();
        await AgentConfigurationTestContext.WriteAsync(higher, disabled).DefaultTimeout();

        var results = await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Project, [client]).DefaultTimeout();

        Assert.Equal(AgentConfigurationStatus.Failed, Assert.Single(results).Status);
        Assert.Equal(existing, await File.ReadAllTextAsync(target).DefaultTimeout());
        Assert.Equal(disabled, await File.ReadAllTextAsync(higher).DefaultTimeout());
        Assert.False(client.HasIntegrationRegistration(_context.Project, AgentConfigurationScope.Project, _context.Sources));
    }

    [Fact]
    public async Task Copilot_ProjectTargetThatAlsoIsTheUserFileKeepsItsProjectPrecedence()
    {
        _context.SetVariable("COPILOT_HOME", Path.Combine(_context.Project.FullName, ".github", "copilot"));
        var target = _context.Copilot.GetIntegrationConfigPath(AgentConfigurationScope.Project, _context.Project);
        var lower = Path.Combine(_context.Project.FullName, ".claude", "settings.json");
        const string disabled = """{"enabledPlugins":{"aspire@aspire-skills":false}}""";
        await AgentConfigurationTestContext.WriteAsync(lower, disabled).DefaultTimeout();

        var results = await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Project, [_context.Copilot]).DefaultTimeout();

        Assert.Equal(AgentConfigurationStatus.Configured, Assert.Single(results).Status);
        Assert.Equal(disabled, await File.ReadAllTextAsync(lower).DefaultTimeout());
        Assert.True(AgentConfiguration.ReadObject(target)!["enabledPlugins"]!["aspire@aspire-skills"]!.GetValue<bool>());
        Assert.True(_context.Copilot.HasIntegrationRegistration(_context.Project, AgentConfigurationScope.Project, _context.Sources));
    }

    [Theory]
    [InlineData(".claude/settings.json")]
    [InlineData(".claude/settings.local.json")]
    public async Task Copilot_ProjectRegistrationOverridesClaudeProjectDisable(string claudePath)
    {
        var target = _context.Copilot.GetIntegrationConfigPath(AgentConfigurationScope.Project, _context.Project);
        var lower = Path.Combine(_context.Project.FullName, claudePath);
        const string disabled = """{"enabledPlugins":{"aspire@aspire-skills":false}}""";
        await AgentConfigurationTestContext.WriteAsync(lower, disabled).DefaultTimeout();

        var results = await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Project, [_context.Copilot]).DefaultTimeout();

        Assert.Equal(AgentConfigurationStatus.Configured, Assert.Single(results).Status);
        Assert.Equal(disabled, await File.ReadAllTextAsync(lower).DefaultTimeout());
        Assert.True(AgentConfiguration.ReadObject(target)!["enabledPlugins"]!["aspire@aspire-skills"]!.GetValue<bool>());
        Assert.True(_context.Copilot.HasIntegrationRegistration(_context.Project, AgentConfigurationScope.Project, _context.Sources));
    }

    [Theory]
    [InlineData("copilot", "false")]
    [InlineData("claude", "false")]
    [InlineData("copilot", "\"false\"")]
    [InlineData("claude", "\"false\"")]
    public async Task Plugins_TargetDisableIsNotOverwritten(string clientId, string value)
    {
        var client = _context.Clients.Single(client => string.Equals(client.Id, clientId, StringComparisons.AgentClientId));
        var target = client.GetIntegrationConfigPath(AgentConfigurationScope.Project, _context.Project);
        var disabled = $$$"""{"enabledPlugins":{"aspire@aspire-skills":{{{value}}}}}""";
        await AgentConfigurationTestContext.WriteAsync(target, disabled).DefaultTimeout();

        var results = await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Project, [client]).DefaultTimeout();

        Assert.Equal(AgentConfigurationStatus.Failed, Assert.Single(results).Status);
        Assert.Equal(disabled, await File.ReadAllTextAsync(target).DefaultTimeout());
    }

    [Theory]
    [InlineData("copilot", false)]
    [InlineData("copilot", true)]
    [InlineData("claude", false)]
    [InlineData("claude", true)]
    public async Task Plugins_CustomSourceHonorsEachPluginKeyAndItsPrecedence(string clientId, bool higherDisable)
    {
        _context.Configuration["skillSources:default:enabled"] = "false";
        _context.Configuration["skillSources:team:repository"] = "example/team";
        _context.Configuration["skillSources:team:plugins:0"] = "api";
        _context.Configuration["skillSources:team:plugins:1"] = "web";
        var client = _context.Clients.Single(value => string.Equals(value.Id, clientId, StringComparisons.AgentClientId));
        var user = client.GetIntegrationConfigPath(AgentConfigurationScope.Global, _context.Project);
        var target = client.GetIntegrationConfigPath(AgentConfigurationScope.Project, _context.Project);
        const string userContent = """{"enabledPlugins":{"api@team":false,"web@team":true}}""";
        await AgentConfigurationTestContext.WriteAsync(user, userContent).DefaultTimeout();
        if (higherDisable)
        {
            await AgentConfigurationTestContext.WriteAsync(
                Path.Combine(Path.GetDirectoryName(target)!, "settings.local.json"),
                """{"enabledPlugins":{"web@team":false}}""").DefaultTimeout();
            // A higher layer that only sets another plugin does not hide the lower disable.
            var managedDirectory = string.Equals(clientId, "copilot", StringComparisons.AgentClientId)
                ? AgentPath.GetManagedSettingsDirectory(_context.ExecutionContext, _context.Environment, "GitHubCopilot", "github-copilot")
                : _context.ClaudeManagedDirectory;
            await AgentConfigurationTestContext.WriteAsync(
                Path.Combine(managedDirectory, "managed-settings.json"),
                """{"enabledPlugins":{"api@team":true}}""").DefaultTimeout();
        }

        var results = await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Project, [client]).DefaultTimeout();

        Assert.Equal(higherDisable ? AgentConfigurationStatus.Failed : AgentConfigurationStatus.Configured, Assert.Single(results).Status);
        Assert.Equal(userContent, await File.ReadAllTextAsync(user).DefaultTimeout());
        if (higherDisable)
        {
            Assert.False(File.Exists(target));
        }
        else
        {
            var plugins = AgentConfiguration.ReadObject(target)!["enabledPlugins"]!;
            Assert.True(plugins["api@team"]!.GetValue<bool>());
            Assert.True(plugins["web@team"]!.GetValue<bool>());
        }
    }

    [Theory]
    [InlineData("copilot", false)]
    [InlineData("copilot", true)]
    [InlineData("claude", false)]
    [InlineData("claude", true)]
    public async Task Plugins_ManagedSettingOverridesProjectLocalSetting(string clientId, bool managedEnabled)
    {
        var client = _context.Clients.Single(value => string.Equals(value.Id, clientId, StringComparisons.AgentClientId));
        var target = client.GetIntegrationConfigPath(AgentConfigurationScope.Project, _context.Project);
        var local = Path.Combine(Path.GetDirectoryName(target)!, "settings.local.json");
        var managedDirectory = string.Equals(clientId, "copilot", StringComparisons.AgentClientId)
            ? AgentPath.GetManagedSettingsDirectory(_context.ExecutionContext, _context.Environment, "GitHubCopilot", "github-copilot")
            : _context.ClaudeManagedDirectory;
        var managed = Path.Combine(managedDirectory, "managed-settings.json");
        const string disabled = """{"enabledPlugins":{"aspire@aspire-skills":false}}""";
        var managedContent = managedEnabled
            ? """{"enabledPlugins":{"aspire@aspire-skills":true}}"""
            : disabled;
        await AgentConfigurationTestContext.WriteAsync(local, disabled).DefaultTimeout();
        await AgentConfigurationTestContext.WriteAsync(managed, managedContent).DefaultTimeout();

        var results = await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Project, [client]).DefaultTimeout();

        Assert.Equal(managedEnabled ? AgentConfigurationStatus.Configured : AgentConfigurationStatus.Failed, Assert.Single(results).Status);
        Assert.Equal(disabled, await File.ReadAllTextAsync(local).DefaultTimeout());
        Assert.Equal(managedContent, await File.ReadAllTextAsync(managed).DefaultTimeout());
        Assert.Equal(managedEnabled, File.Exists(target));
        if (managedEnabled)
        {
            Assert.True(client.HasIntegrationRegistration(_context.Project, AgentConfigurationScope.Project, _context.Sources));
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Claude_ManagedFragmentOverridesManagedSettings(bool managedEnabled, bool fragmentEnabled)
    {
        var target = _context.ClaudeCode.GetIntegrationConfigPath(AgentConfigurationScope.Project, _context.Project);
        var managed = Path.Combine(_context.ClaudeManagedDirectory, "managed-settings.json");
        var fragment = Path.Combine(_context.ClaudeManagedDirectory, "managed-settings.d", "team.json");
        const string enabled = """{"enabledPlugins":{"aspire@aspire-skills":true}}""";
        const string disabled = """{"enabledPlugins":{"aspire@aspire-skills":false}}""";
        await AgentConfigurationTestContext.WriteAsync(managed, managedEnabled ? enabled : disabled).DefaultTimeout();
        await AgentConfigurationTestContext.WriteAsync(fragment, fragmentEnabled ? enabled : disabled).DefaultTimeout();

        var results = await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Project, [_context.ClaudeCode]).DefaultTimeout();

        Assert.Equal(fragmentEnabled ? AgentConfigurationStatus.Configured : AgentConfigurationStatus.Failed, Assert.Single(results).Status);
        Assert.Equal(fragmentEnabled, File.Exists(target));
        Assert.Equal(fragmentEnabled,
            _context.ClaudeCode.HasIntegrationRegistration(_context.Project, AgentConfigurationScope.Project, _context.Sources));
    }

    [Fact]
    public async Task Copilot_LocalEnableOverridesClaudeLocalDisable()
    {
        var copilotLocal = Path.Combine(_context.Project.FullName, ".github", "copilot", "settings.local.json");
        var claudeLocal = Path.Combine(_context.Project.FullName, ".claude", "settings.local.json");
        await AgentConfigurationTestContext.WriteAsync(claudeLocal, """{"enabledPlugins":{"aspire@aspire-skills":false}}""").DefaultTimeout();
        await AgentConfigurationTestContext.WriteAsync(copilotLocal, """{"enabledPlugins":{"aspire@aspire-skills":true}}""").DefaultTimeout();

        var results = await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Project, [_context.Copilot]).DefaultTimeout();

        Assert.Equal(AgentConfigurationStatus.Configured, Assert.Single(results).Status);
        Assert.True(_context.Copilot.HasIntegrationRegistration(_context.Project, AgentConfigurationScope.Project, _context.Sources));
    }

    [Theory]
    [InlineData(false, false, """{"strictKnownMarketplaces":[{"source":"github","repo":"microsoft/aspire-skills"}]}""")]
    [InlineData(false, true, """{"blockedMarketplaces":[]}""")]
    [InlineData(true, false, """{"blockedMarketplaces":[]}""")]
    public async Task Claude_LeavesMarketplacePolicyEnforcementToTheClient(bool fragment, bool existingTarget, string policy)
    {
        var managed = fragment
            ? Path.Combine(_context.ClaudeManagedDirectory, "managed-settings.d", "team.json")
            : Path.Combine(_context.ClaudeManagedDirectory, "managed-settings.json");
        await AgentConfigurationTestContext.WriteAsync(managed, policy);
        var target = Path.Combine(_context.Project.FullName, ".claude", "settings.json");
        const string existing = """{"model":"preserved"}""";
        if (existingTarget)
        {
            await AgentConfigurationTestContext.WriteAsync(target, existing);
        }
        var timestamp = File.GetLastWriteTimeUtc(target);

        var results = await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Project, [_context.ClaudeCode]);

        Assert.Equal(AgentConfigurationStatus.Failed, Assert.Single(results).Status);
        Assert.Equal(policy, await File.ReadAllTextAsync(managed));
        Assert.Equal(existingTarget, File.Exists(target));
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(target));
        if (existingTarget)
        {
            Assert.Equal(existing, await File.ReadAllTextAsync(target));
        }
        else
        {
            Assert.Empty(_context.Project.EnumerateFileSystemInfos());
        }
        Assert.Empty(_context.Home.EnumerateFileSystemInfos());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Claude_PreservesTheDestinationSourceRatherThanAnInheritedPin(bool pinnedDestination)
    {
        var source = pinnedDestination
            ? """{"source":"github","repo":"microsoft/aspire-skills","ref":"approved-release"}"""
            : """{"source":"github","repo":"microsoft/aspire-skills"}""";
        var user = Path.Combine(_context.ClaudeDirectory, "settings.json");
        const string inherited = """{"extraKnownMarketplaces":{"aspire-skills":{"source":{"source":"github","repo":"microsoft/aspire-skills","ref":"other-release"}}}}""";
        await AgentConfigurationTestContext.WriteAsync(user, inherited);
        var target = Path.Combine(_context.Project.FullName, ".claude", "settings.json");
        await AgentConfigurationTestContext.WriteAsync(target, $$"""{"extraKnownMarketplaces":{"aspire-skills":{"source": {{source}} } } }""");

        var results = await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Project, [_context.ClaudeCode]);

        Assert.Equal(AgentConfigurationStatus.Configured, Assert.Single(results).Status);
        var settings = JsonNode.Parse(await File.ReadAllTextAsync(target))!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(source), settings["extraKnownMarketplaces"]!["aspire-skills"]!["source"]));
        Assert.True(settings["enabledPlugins"]!["aspire@aspire-skills"]!.GetValue<bool>());
        Assert.Equal(inherited, await File.ReadAllTextAsync(user));
    }

    [Fact]
    public async Task Claude_UsesDocumentedConfigDirectoryOverrideWithoutChangingUserMcp()
    {
        var custom = Path.Combine(_context.Home.FullName, "claude-work");
        _context.SetVariable("CLAUDE_CONFIG_DIR", custom);
        var state = Path.Combine(custom, ".claude.json");
        const string existing = """{"oauthAccount":{"accountUuid":"preserved"},"projects":{},"theme":"dark"}""";
        await AgentConfigurationTestContext.WriteAsync(state, existing).DefaultTimeout();

        var results = await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Global, [_context.ClaudeCode]).DefaultTimeout();

        Assert.All(results, result => Assert.Equal(AgentConfigurationStatus.Configured, result.Status));
        Assert.True(File.Exists(Path.Combine(custom, "settings.json")));
        Assert.False(File.Exists(Path.Combine(_context.Home.FullName, ".claude.json")));
        Assert.Equal(existing, await File.ReadAllTextAsync(state).DefaultTimeout());
    }

    [Fact]
    public async Task Copilot_UserOverride_PreservesTheRequestedScope()
    {
        _context.SetVariable("COPILOT_HOME", Path.Combine(_context.Project.FullName, ".github", "copilot"));
        var results = await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Global, [_context.Copilot]).DefaultTimeout();
        var repeated = await _context.ConfigureIntegrationAsync(AgentConfigurationScope.Global, [_context.Copilot]).DefaultTimeout();

        Assert.Equal(AgentConfigurationStatus.Configured, Assert.Single(results).Status);
        Assert.Equal(Path.Combine(_context.Project.FullName, ".github", "copilot", "settings.json"), results[0].TargetPath);
        Assert.NotNull(results[0].Configuration);
        Assert.True(JsonNode.DeepEquals(AgentConfiguration.ReadObject(results[0].TargetPath), results[0].Configuration));
        Assert.Equal([results[0].TargetPath], Directory.EnumerateFiles(_context.Project.FullName, "*", SearchOption.AllDirectories));
        Assert.Empty(_context.Home.EnumerateFileSystemInfos());
        Assert.Equal(AgentConfigurationStatus.Unchanged, Assert.Single(repeated).Status);
        Assert.True(JsonNode.DeepEquals(results[0].Configuration, repeated[0].Configuration));
    }

    [Fact]
    public async Task SharedSettings_ArePublishedOnceAndReportBothClients()
    {
        _context.SetVariable("COPILOT_HOME", _context.ClaudeDirectory);

        var results = await _context.ConfigureIntegrationAsync(
            AgentConfigurationScope.Global, [_context.Copilot, _context.ClaudeCode]);

        var result = Assert.Single(results);
        Assert.Equal(AgentConfigurationStatus.Configured, result.Status);
        Assert.Equal([_context.Copilot, _context.ClaudeCode], result.Clients);
        Assert.Equal([result.TargetPath], Directory.EnumerateFiles(_context.Home.FullName, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    public async Task SharedSettings_MustSatisfyEverySelectedClientsPolicy(string suffix)
    {
        _context.SetVariable("COPILOT_HOME", Path.Combine(_context.ClaudeDirectory, suffix));
        var path = Path.Combine(_context.ClaudeDirectory, "settings.json");
        const string original = """{"preserved":true}""";
        await AgentConfigurationTestContext.WriteAsync(path, original);
        await AgentConfigurationTestContext.WriteAsync(
            Path.Combine(_context.ClaudeManagedDirectory, "managed-settings.json"),
            """{"enabledPlugins":{"aspire@aspire-skills":false}}""");

        var results = await _context.ConfigureIntegrationAsync(
            AgentConfigurationScope.Global, [_context.Copilot, _context.ClaudeCode]);

        var result = Assert.Single(results);
        Assert.Equal(AgentConfigurationStatus.Failed, result.Status);
        Assert.Null(result.Configuration);
        Assert.Equal([_context.Copilot, _context.ClaudeCode], result.Clients);
        Assert.Equal(original, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task OneUnreadableFile_DoesNotStopIndependentClients()
    {
        var unreadable = Path.Combine(_context.Project.FullName, ".github", "copilot", "settings.json");
        Directory.CreateDirectory(unreadable);
        var results = await _context.ConfigureIntegrationAsync(
            AgentConfigurationScope.Project, [_context.Copilot, _context.ClaudeCode]);

        Assert.Equal([AgentConfigurationStatus.Failed, AgentConfigurationStatus.Configured], results.Select(result => result.Status));
        Assert.False(string.IsNullOrWhiteSpace(results[0].Message));
        Assert.True(File.Exists(Path.Combine(_context.Project.FullName, ".claude", "settings.json")));
    }

    [Fact]
    public async Task Cancellation_PropagatesWithoutCreatingConfiguration()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _context.ConfigureIntegrationAsync(
            AgentConfigurationScope.Project, [_context.Copilot], cancellation.Token)).DefaultTimeout();

        Assert.Empty(_context.Project.EnumerateFileSystemInfos());
        Assert.Empty(_context.Home.EnumerateFileSystemInfos());
    }

    public void Dispose() => _context.Dispose();

    private Task<bool?> ConfigureClaudeProjectAsync() => ConfigureClaudeAsync(_context.ClaudeCode, AgentConfigurationScope.Project);

    // Returns null when registration leaves autoUpdate unset.
    private async Task<bool?> ConfigureClaudeAsync(IAgentClient client, AgentConfigurationScope scope)
    {
        var result = Assert.Single(await _context.ConfigureIntegrationAsync(scope, [client]));
        Assert.Equal(AgentConfigurationStatus.Configured, result.Status);
        return AgentConfiguration.ReadObject(result.TargetPath)!["extraKnownMarketplaces"]!["aspire-skills"]!["autoUpdate"]?.GetValue<bool>();
    }

    private static Task WriteCacheAsync(string directory, bool autoUpdate) => AgentConfigurationTestContext.WriteAsync(
        Path.Combine(directory, "known_marketplaces.json"),
        new JsonObject { ["aspire-skills"] = new JsonObject { ["autoUpdate"] = autoUpdate } }.ToJsonString());

    private static Task WriteEnvAsync(string path, JsonObject env) => AgentConfigurationTestContext.WriteAsync(
        path, new JsonObject { ["env"] = env }.ToJsonString());

    // Writes no file for null, and an entry without autoUpdate for "omit".
    private static async Task WriteMarketplaceAsync(string path, string? autoUpdate)
    {
        if (autoUpdate is null)
        {
            return;
        }

        var marketplace = new JsonObject { ["source"] = new JsonObject { ["source"] = "github", ["repo"] = "microsoft/aspire-skills" } };
        if (autoUpdate != "omit")
        {
            marketplace["autoUpdate"] = bool.Parse(autoUpdate);
        }

        await AgentConfigurationTestContext.WriteAsync(path,
            new JsonObject { ["extraKnownMarketplaces"] = new JsonObject { ["aspire-skills"] = marketplace } }.ToJsonString());
    }
}
