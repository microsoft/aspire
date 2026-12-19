// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Utils;
using Microsoft.Extensions.Configuration;

namespace Aspire.Cli.Tests.Utils;

public class CliHostEnvironmentTests
{
    [Fact]
    public void SupportsInteractiveInput_ReturnsTrue_WhenNoConfigSet()
    {
        // Arrange
        var configuration = new ConfigurationBuilder().Build();

        // Act
        var env = new CliHostEnvironment(configuration, nonInteractive: false, isInputRedirected: false, isOutputRedirected: false, isErrorRedirected: false);

        // Assert
        Assert.True(env.SupportsInteractiveInput);
        Assert.True(env.SupportsInteractiveTerminalInput);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void SupportsInteractiveInput_ReturnsFalse_WhenConsoleHandleIsRedirected(bool isInputRedirected, bool isOutputRedirected, bool isErrorRedirected)
    {
        var configuration = new ConfigurationBuilder().Build();

        var env = new CliHostEnvironment(configuration, nonInteractive: false, isInputRedirected, isOutputRedirected, isErrorRedirected);

        Assert.False(env.SupportsInteractiveInput);
        Assert.True(env.SupportsInteractiveTerminalInput);
    }

    [Fact]
    public void SupportsInteractiveInput_ReturnsTrue_WhenExtensionPromptsEnabledAndConsoleIsRedirected()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ASPIRE_EXTENSION_ENDPOINT"] = "localhost:1234",
                ["ASPIRE_EXTENSION_PROMPT_ENABLED"] = "true"
            })
            .Build();

        var env = new CliHostEnvironment(configuration, nonInteractive: false, isInputRedirected: true, isOutputRedirected: true, isErrorRedirected: true);

        Assert.True(env.SupportsInteractiveInput);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "true")]
    public void SupportsInteractiveTerminalInput_ReturnsFalse_WhenNonInteractiveOrCI(bool nonInteractive, string? ci)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CI"] = ci
            })
            .Build();

        var env = new CliHostEnvironment(configuration, nonInteractive, isInputRedirected: false, isOutputRedirected: false, isErrorRedirected: false);

        Assert.False(env.SupportsInteractiveTerminalInput);
    }

    [Fact]
    public void SupportsInteractiveOutput_DependsOnConsoleHandles_WhenNoConfigSet()
    {
        // Arrange
        var configuration = new ConfigurationBuilder().Build();

        // Act
        var env = new CliHostEnvironment(configuration, nonInteractive: false);

        // Assert — result depends on whether the test host has valid console handles
        // (true in a real terminal, false in redirected/CI environments).
        // The important contract: it should NOT throw.
        _ = env.SupportsInteractiveOutput;
    }

    [Fact]
    public void SupportsInteractiveOutput_ReturnsFalse_WhenOutputIsRedirected()
    {
        var configuration = new ConfigurationBuilder().Build();

        var env = new CliHostEnvironment(configuration, nonInteractive: false, isInputRedirected: false, isOutputRedirected: true, isErrorRedirected: false);

        Assert.False(env.SupportsInteractiveOutput);
    }

    [Fact]
    public void SupportsInteractiveOutput_ReturnsFalse_WhenOutputIsRedirectedInPlaygroundMode()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ASPIRE_PLAYGROUND"] = "true"
            })
            .Build();

        var env = new CliHostEnvironment(configuration, nonInteractive: false, isInputRedirected: false, isOutputRedirected: true, isErrorRedirected: false);

        Assert.False(env.SupportsInteractiveOutput);
    }

    [PlatformSpecific(TestPlatforms.AnyUnix)]
    [Fact]
    public void SupportsInteractiveOutput_ReturnsTrue_WhenOutputIsNotRedirected()
    {
        var configuration = new ConfigurationBuilder().Build();

        var env = new CliHostEnvironment(configuration, nonInteractive: false, isInputRedirected: false, isOutputRedirected: false, isErrorRedirected: false);

        Assert.True(env.SupportsInteractiveOutput);
    }

    [Theory]
    [InlineData("ASPIRE_NON_INTERACTIVE", "true")]
    [InlineData("ASPIRE_NON_INTERACTIVE", "1")]
    public void SupportsInteractiveInput_ReturnsFalse_WhenNonInteractiveSet(string key, string value)
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [key] = value
            })
            .Build();

        // Act
        var env = new CliHostEnvironment(configuration, nonInteractive: false);

        // Assert
        Assert.False(env.SupportsInteractiveInput);
    }

    [Theory]
    [InlineData("ASPIRE_NON_INTERACTIVE", "true")]
    [InlineData("ASPIRE_NON_INTERACTIVE", "1")]
    public void SupportsInteractiveOutput_ReturnsFalse_WhenNonInteractiveSet(string key, string value)
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [key] = value
            })
            .Build();

        // Act
        var env = new CliHostEnvironment(configuration, nonInteractive: false);

        // Assert
        Assert.False(env.SupportsInteractiveOutput);
    }

    [Theory]
    [InlineData("CI", "true")]
    [InlineData("CI", "1")]
    [InlineData("GITHUB_ACTIONS", "true")]
    [InlineData("AZURE_PIPELINES", "True")]
    [InlineData("TF_BUILD", "1")]
    public void SupportsInteractiveInput_ReturnsFalse_InCIEnvironment(string envVar, string value)
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [envVar] = value
            })
            .Build();

        // Act
        var env = new CliHostEnvironment(configuration, nonInteractive: false);

        // Assert
        Assert.False(env.SupportsInteractiveInput);
    }

    [Fact]
    public void SupportsInteractiveInput_ReturnsTrue_WhenExtensionPromptsEnabledInCI()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ASPIRE_EXTENSION_ENDPOINT"] = "localhost:1234",
                ["ASPIRE_EXTENSION_PROMPT_ENABLED"] = "true",
                ["ASPIRE_NON_INTERACTIVE"] = "true",
                ["GITHUB_ACTIONS"] = "true"
            })
            .Build();

        var env = new CliHostEnvironment(configuration, nonInteractive: false);

        Assert.True(env.SupportsInteractiveInput);
    }

    [Fact]
    public void SupportsInteractiveInput_ExplicitNonInteractiveOptionOverridesExtensionPrompts()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ASPIRE_EXTENSION_ENDPOINT"] = "localhost:1234",
                ["ASPIRE_EXTENSION_PROMPT_ENABLED"] = "true"
            })
            .Build();

        var env = new CliHostEnvironment(configuration, nonInteractive: true);

        Assert.False(env.SupportsInteractiveInput);
    }

    [Theory]
    [InlineData("CI", "true")]
    [InlineData("CI", "1")]
    [InlineData("GITHUB_ACTIONS", "true")]
    [InlineData("AZURE_PIPELINES", "True")]
    public void SupportsInteractiveOutput_ReturnsFalse_InCIEnvironment(string envVar, string value)
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [envVar] = value
            })
            .Build();

        // Act
        var env = new CliHostEnvironment(configuration, nonInteractive: false);

        // Assert
        Assert.False(env.SupportsInteractiveOutput);
    }

    [Fact]
    public void SupportsAnsi_ReturnsFalse_WhenNO_COLORSet()
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NO_COLOR"] = "1"
            })
            .Build();

        // Act
        var env = new CliHostEnvironment(configuration, nonInteractive: false);

        // Assert
        Assert.False(env.SupportsAnsi);
    }

    [Fact]
    public void SupportsInteractiveInput_ReturnsFalse_WhenNonInteractiveTrue()
    {
        // Arrange
        var configuration = new ConfigurationBuilder().Build();

        // Act
        var env = new CliHostEnvironment(configuration, nonInteractive: true);

        // Assert
        Assert.False(env.SupportsInteractiveInput);
    }

    [Fact]
    public void SupportsInteractiveOutput_ReturnsFalse_WhenNonInteractiveTrue()
    {
        // Arrange
        var configuration = new ConfigurationBuilder().Build();

        // Act
        var env = new CliHostEnvironment(configuration, nonInteractive: true);

        // Assert
        Assert.False(env.SupportsInteractiveOutput);
    }

    [Fact]
    public void SupportsAnsi_RespectsAnsiConfiguration_WhenNonInteractiveTrue()
    {
        // Arrange - --non-interactive should not suppress ANSI when it is explicitly enabled.
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ASPIRE_ANSI_PASS_THRU"] = "true"
            })
            .Build();

        // Act
        var env = new CliHostEnvironment(configuration, nonInteractive: true);

        // Assert
        Assert.True(env.SupportsAnsi);
    }

    [Fact]
    public void SupportsInteractiveInput_ReturnsTrue_WhenPlaygroundModeSet()
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ASPIRE_PLAYGROUND"] = "true"
            })
            .Build();

        // Act
        var env = new CliHostEnvironment(configuration, nonInteractive: false);

        // Assert
        Assert.True(env.SupportsInteractiveInput);
    }

    [Fact]
    public void SupportsInteractiveOutput_ReturnsTrue_WhenPlaygroundModeSet()
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ASPIRE_PLAYGROUND"] = "true"
            })
            .Build();

        // Act
        var env = new CliHostEnvironment(configuration, nonInteractive: false, isInputRedirected: false, isOutputRedirected: false, isErrorRedirected: false);

        // Assert
        Assert.True(env.SupportsInteractiveOutput);
    }

    [Fact]
    public void SupportsInteractiveInput_ReturnsTrue_WhenPlaygroundModeSet_EvenInCI()
    {
        // Arrange - ASPIRE_PLAYGROUND should override CI environment detection
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ASPIRE_PLAYGROUND"] = "true",
                ["CI"] = "true"
            })
            .Build();

        // Act
        var env = new CliHostEnvironment(configuration, nonInteractive: false);

        // Assert
        Assert.True(env.SupportsInteractiveInput);
    }

    [Fact]
    public void SupportsInteractiveOutput_ReturnsTrue_WhenPlaygroundModeSet_EvenInCI()
    {
        // Arrange - ASPIRE_PLAYGROUND should override CI environment detection
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ASPIRE_PLAYGROUND"] = "true",
                ["GITHUB_ACTIONS"] = "true"
            })
            .Build();

        // Act
        var env = new CliHostEnvironment(configuration, nonInteractive: false, isInputRedirected: false, isOutputRedirected: false, isErrorRedirected: false);

        // Assert
        Assert.True(env.SupportsInteractiveOutput);
    }

    [Fact]
    public void SupportsInteractiveInput_ReturnsFalse_WhenNonInteractiveIsTrue_EvenWithPlaygroundMode()
    {
        // Arrange - --non-interactive should take precedence over ASPIRE_PLAYGROUND
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ASPIRE_PLAYGROUND"] = "true"
            })
            .Build();

        // Act
        var env = new CliHostEnvironment(configuration, nonInteractive: true);

        // Assert
        // --non-interactive takes precedence over ASPIRE_PLAYGROUND
        Assert.False(env.SupportsInteractiveInput);
    }

    [Fact]
    public void SupportsInteractiveOutput_ReturnsFalse_WhenNonInteractiveIsTrue_EvenWithPlaygroundMode()
    {
        // Arrange - --non-interactive should take precedence over ASPIRE_PLAYGROUND
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ASPIRE_PLAYGROUND"] = "true"
            })
            .Build();

        // Act
        var env = new CliHostEnvironment(configuration, nonInteractive: true);

        // Assert
        // --non-interactive takes precedence over ASPIRE_PLAYGROUND
        Assert.False(env.SupportsInteractiveOutput);
    }

    [Fact]
    public void SupportsInteractiveInput_ReturnsFalse_WhenPlaygroundModeSetToFalse()
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ASPIRE_PLAYGROUND"] = "false",
                ["CI"] = "true"
            })
            .Build();

        // Act
        var env = new CliHostEnvironment(configuration, nonInteractive: false);

        // Assert
        Assert.False(env.SupportsInteractiveInput);
    }

    [Fact]
    public void SupportsAnsi_ReturnsTrue_WhenPlaygroundModeSet()
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ASPIRE_PLAYGROUND"] = "true"
            })
            .Build();

        // Act
        var env = new CliHostEnvironment(configuration, nonInteractive: false);

        // Assert
        Assert.True(env.SupportsAnsi);
    }

    [Fact]
    public void SupportsAnsi_ReturnsTrue_WhenPlaygroundModeSet_EvenWithNO_COLOR()
    {
        // Arrange - ASPIRE_PLAYGROUND should override NO_COLOR
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ASPIRE_PLAYGROUND"] = "true",
                ["NO_COLOR"] = "1"
            })
            .Build();

        // Act
        var env = new CliHostEnvironment(configuration, nonInteractive: false);

        // Assert
        Assert.True(env.SupportsAnsi);
    }

    [Theory]
    [InlineData("ASPIRE_ANSI_PASS_THRU", "true")]
    [InlineData("ASPIRE_ANSI_PASS_THRU", "1")]
    public void SupportsAnsi_ReturnsTrue_WhenAnsiPassThruSet(string key, string value)
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [key] = value
            })
            .Build();

        // Act
        var env = new CliHostEnvironment(configuration, nonInteractive: false);

        // Assert
        Assert.True(env.SupportsAnsi);
    }

    [Fact]
    public void SupportsAnsi_ReturnsTrue_WhenAnsiPassThruSet_EvenWithNO_COLOR()
    {
        // Arrange - ASPIRE_ANSI_PASS_THRU should take precedence over NO_COLOR
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ASPIRE_ANSI_PASS_THRU"] = "true",
                ["NO_COLOR"] = "1"
            })
            .Build();

        // Act
        var env = new CliHostEnvironment(configuration, nonInteractive: false);

        // Assert
        Assert.True(env.SupportsAnsi);
    }
}
