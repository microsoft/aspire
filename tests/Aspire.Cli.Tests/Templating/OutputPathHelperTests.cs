// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using Aspire.Cli.Commands;
using Aspire.Cli.Templating;
using Aspire.Cli.Tests.TestServices;

namespace Aspire.Cli.Tests.Templating;

public class OutputPathHelperTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public void EnsureOutputFileCanBeWritten_RejectsDirectoriesAndEscapingPaths()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var output = workspace.CreateDirectory("output");
        var directory = workspace.CreateDirectory("output/apphost.cs");

        Assert.Throws<IOException>(() => OutputPathHelper.EnsureOutputFileCanBeWritten(output.FullName, directory.FullName));
        Assert.Throws<IOException>(() => OutputPathHelper.EnsureOutputFileCanBeWritten(output.FullName, Path.Combine(workspace.Path, "apphost.cs")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SkipOnPlatform(TestPlatforms.Windows, "Unprivileged symbolic link creation is not reliably available on Windows.")]
    public void EnsureOutputFileCanBeWritten_RejectsFileAndParentDirectoryLinks(bool directoryLink)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var output = workspace.CreateDirectory("output");
        var outside = workspace.CreateDirectory("outside");
        var target = Path.Combine(outside.FullName, "apphost.cs");
        File.WriteAllText(target, "Keep me");
        string filePath;
        if (directoryLink)
        {
            Directory.CreateSymbolicLink(Path.Combine(output.FullName, "nested"), outside.FullName);
            filePath = Path.Combine(output.FullName, "nested", "apphost.cs");
        }
        else
        {
            filePath = Path.Combine(output.FullName, "apphost.cs");
            File.CreateSymbolicLink(filePath, target);
        }

        Assert.Throws<IOException>(() => OutputPathHelper.EnsureOutputFileCanBeWritten(output.FullName, filePath));
        Assert.Equal("Keep me", File.ReadAllText(target));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResolveOutputPath_CancellationLeavesNonEmptyDirectoryUntouched(bool explicitOutput)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var directory = workspace.CreateDirectory("output");
        var existingFile = Path.Combine(directory.FullName, "existing.txt");
        await File.WriteAllTextAsync(existingFile, "Keep me");
        var command = new Command("new");
        command.Options.Add(NewCommand.s_allowNonEmptyOption);
        var interaction = new TestInteractionService();
        interaction.SetupCancellationResponse();

        await Assert.ThrowsAsync<OperationCanceledException>(() => OutputPathHelper.ResolveOutputPathAsync(
            explicitOutput ? directory.FullName : null,
            workspace.Path,
            () => Task.FromResult(directory.FullName),
            interaction,
            command.Parse(""),
            TestHelpers.CreateInteractiveHostEnvironment(),
            CancellationToken.None));

        Assert.Equal("Keep me", await File.ReadAllTextAsync(existingFile));
        Assert.Equal(["existing.txt"], Directory.GetFileSystemEntries(directory.FullName).Select(Path.GetFileName));
    }

    [Fact]
    public void CreateOutputPathValidator_AllowsNonEmptyDirectoryForConfirmation()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var directory = workspace.CreateDirectory("output");
        File.WriteAllText(Path.Combine(directory.FullName, "existing.txt"), "Keep me");
        var validator = OutputPathHelper.CreateOutputPathValidator(workspace.Path, allowNonEmpty: true);

        Assert.True(validator(directory.FullName).Successful);
        Assert.False(validator("invalid\0path").Successful);
    }

    [Fact]
    public void GetUniqueDefaultOutputPath_ReturnsTemplateName_WhenDirectoryDoesNotExist()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var result = OutputPathHelper.GetUniqueDefaultOutputPath("aspire-starter", workspace.WorkspaceRoot.FullName);

        Assert.Equal("./aspire-starter", result);
    }

    [Fact]
    public void GetUniqueDefaultOutputPath_ReturnsTemplateName_WhenDirectoryExistsButIsEmpty()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        workspace.CreateDirectory("aspire-starter");

        var result = OutputPathHelper.GetUniqueDefaultOutputPath("aspire-starter", workspace.WorkspaceRoot.FullName);

        Assert.Equal("./aspire-starter", result);
    }

    [Fact]
    public void GetUniqueDefaultOutputPath_AppendsSuffix_WhenDirectoryExistsAndIsNonEmpty()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var dir = workspace.CreateDirectory("aspire-starter");
        File.WriteAllText(Path.Combine(dir.FullName, "file.txt"), "content");

        var result = OutputPathHelper.GetUniqueDefaultOutputPath("aspire-starter", workspace.WorkspaceRoot.FullName);

        Assert.Equal("./aspire-starter-2", result);
    }

    [Fact]
    public void GetUniqueDefaultOutputPath_IncrementsUntilUnique()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        // Create non-empty directories for aspire-starter and aspire-starter-2
        foreach (var name in new[] { "aspire-starter", "aspire-starter-2" })
        {
            var dir = workspace.CreateDirectory(name);
            File.WriteAllText(Path.Combine(dir.FullName, "file.txt"), "content");
        }

        var result = OutputPathHelper.GetUniqueDefaultOutputPath("aspire-starter", workspace.WorkspaceRoot.FullName);

        Assert.Equal("./aspire-starter-3", result);
    }

    [Fact]
    public void GetUniqueDefaultOutputPath_SkipsNonEmptyAndUsesEmptySlot()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        // aspire-starter is non-empty, aspire-starter-2 is empty
        var dir = workspace.CreateDirectory("aspire-starter");
        File.WriteAllText(Path.Combine(dir.FullName, "file.txt"), "content");
        workspace.CreateDirectory("aspire-starter-2");

        var result = OutputPathHelper.GetUniqueDefaultOutputPath("aspire-starter", workspace.WorkspaceRoot.FullName);

        Assert.Equal("./aspire-starter-2", result);
    }

    [Fact]
    public void GetUniqueDefaultOutputPath_StripsInvalidPathCharacters()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var result = OutputPathHelper.GetUniqueDefaultOutputPath("my\0app", workspace.WorkspaceRoot.FullName);

        Assert.Equal("./myapp", result);
    }

    [Fact]
    public void GetUniqueDefaultOutputPath_FallsBackToOutput_WhenAllCharsInvalid()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var result = OutputPathHelper.GetUniqueDefaultOutputPath("\0", workspace.WorkspaceRoot.FullName);

        Assert.Equal("./output", result);
    }

    [Fact]
    public void ValidateOutputPath_ReturnsNull_WhenDirectoryDoesNotExist()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var path = Path.Combine(workspace.WorkspaceRoot.FullName, "new-dir");

        var result = OutputPathHelper.ValidateOutputPath(path, workspace.WorkspaceRoot.FullName);

        Assert.Null(result);
    }

    [Fact]
    public void ValidateOutputPath_ReturnsNull_WhenDirectoryExistsButIsEmpty()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var dir = workspace.CreateDirectory("empty-dir");

        var result = OutputPathHelper.ValidateOutputPath(dir.FullName, workspace.WorkspaceRoot.FullName);

        Assert.Null(result);
    }

    [Fact]
    public void ValidateOutputPath_ReturnsError_WhenDirectoryExistsAndIsNonEmpty()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var dir = workspace.CreateDirectory("non-empty-dir");
        File.WriteAllText(Path.Combine(dir.FullName, "file.txt"), "content");

        var result = OutputPathHelper.ValidateOutputPath(dir.FullName, workspace.WorkspaceRoot.FullName);

        Assert.NotNull(result);
        Assert.Contains(dir.FullName, result);
    }

    [Fact]
    public void CreateOutputPathValidator_ReturnsSuccess_WhenDirectoryDoesNotExist()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var validator = OutputPathHelper.CreateOutputPathValidator(workspace.WorkspaceRoot.FullName);

        var result = validator("./new-dir");

        Assert.True(result.Successful);
    }

    [Fact]
    public void CreateOutputPathValidator_ReturnsSuccess_WhenDirectoryExistsButIsEmpty()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        workspace.CreateDirectory("empty-dir");

        var validator = OutputPathHelper.CreateOutputPathValidator(workspace.WorkspaceRoot.FullName);

        var result = validator("./empty-dir");

        Assert.True(result.Successful);
    }

    [Fact]
    public void CreateOutputPathValidator_ReturnsError_WhenDirectoryExistsAndIsNonEmpty()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var dir = workspace.CreateDirectory("non-empty-dir");
        File.WriteAllText(Path.Combine(dir.FullName, "file.txt"), "content");

        var validator = OutputPathHelper.CreateOutputPathValidator(workspace.WorkspaceRoot.FullName);

        var result = validator("./non-empty-dir");

        Assert.False(result.Successful);
    }
}
