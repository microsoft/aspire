
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Backchannel;
using Aspire.Cli.Commands;
using Aspire.Cli.Interaction;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Tests.Telemetry;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Cli.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Testing;
using Spectre.Console;
using Spectre.Console.Rendering;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.InternalTesting;

namespace Aspire.Cli.Tests.Commands;

public class PublishCommandPromptingIntegrationTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task PublishCommand_RequiredPromptWithoutValue_ReturnsMissingRequiredArgument()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var promptBackchannel = new TestPromptBackchannel();
        promptBackchannel.AddPrompt("database-connection", "Database connection string", InputTypes.Text, "Enter the connection string:", isRequired: true);
        using var stderr = new StringWriter();
        var telemetryLogger = new FakeLogger<AspireCliTelemetry>();
        using var telemetry = new TelemetryFixture(logger: telemetryLogger, executionContext: workspace.CreateExecutionContext());

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator();
            options.DotNetCliRunnerFactory = _ => CreateTestRunnerWithPromptBackchannel(promptBackchannel, waitForCompletion: false);
            options.ErrorTextWriter = stderr;
            options.DisableAnsi = true;
            options.TelemetryFactory = _ => telemetry.Telemetry;
        });

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        var exitCode = await command.Parse("publish").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.MissingRequiredArgument, exitCode);
        Assert.Contains("Database connection string", stderr.ToString());
        Assert.DoesNotContain(telemetryLogger.Collector.GetSnapshot(), record => record.Id.Name == TelemetryConstants.Events.Error);
    }

    [Fact]
    public async Task PublishCommand_RequiredPromptWithDefaultValue_Succeeds()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var promptBackchannel = new TestPromptBackchannel();
        promptBackchannel.AddPrompt("database-connection", "Database connection string", InputTypes.Text, "Enter the connection string:", isRequired: true, defaultValue: "configured-value");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator();
            options.DotNetCliRunnerFactory = _ => CreateTestRunnerWithPromptBackchannel(promptBackchannel);
        });

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        var exitCode = await command.Parse("publish").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var answer = Assert.Single(Assert.Single(promptBackchannel.CompletedPrompts).Answers);
        Assert.Equal("configured-value", answer.Value);
    }

    [Theory]
    [InlineData(InputTypes.Text, "de")]
    [InlineData(InputTypes.SecretText, "de")]
    [InlineData(InputTypes.Number, "1.5")]
    [InlineData(InputTypes.Boolean, "true")]
    [InlineData(InputTypes.Choice, "de")]
    [InlineData(InputTypes.File, "existing.txt")]
    public async Task PublishCommand_RejectedDefaultWhenConsoleCannotPrompt_FailsInsteadOfResubmitting(string inputType, string rejectedDefault)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        if (inputType == InputTypes.File)
        {
            // Use a file that passes the CLI's own path validation so only the AppHost rejection applies.
            rejectedDefault = Path.Combine(workspace.WorkspaceRoot.FullName, rejectedDefault);
            File.WriteAllText(rejectedDefault, "content");
        }

        var promptBackchannel = new TestPromptBackchannel();
        promptBackchannel.AddPrompt("rejected-default", "Value", inputType, "Enter a value:", isRequired: true, defaultValue: rejectedDefault, validationErrors: ["Value was rejected."]);
        using var stderr = new StringWriter();

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator();
            options.DotNetCliRunnerFactory = _ => CreateTestRunnerWithPromptBackchannel(promptBackchannel, waitForCompletion: false);
            options.ErrorTextWriter = stderr;
            options.DisableAnsi = true;
        });

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        var exitCode = await command.Parse("publish").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.MissingRequiredArgument, exitCode);
        Assert.Empty(promptBackchannel.CompletedPrompts);
        Assert.Contains("Value was rejected.", stderr.ToString());
    }

    [Fact]
    public async Task PublishCommand_TextInputPrompt_SendsCorrectKeyPresses()
    {
        // Arrange
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var promptBackchannel = new TestPromptBackchannel();
        var consoleService = new TestInteractionService();

        // Set up the prompt that will be sent from AppHost
        promptBackchannel.AddPrompt("text-prompt-1", "Environment Name", InputTypes.Text, "Enter environment name:", isRequired: true);

        // Set up the expected user response
        consoleService.SetupStringPromptResponse("production");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();
            options.DotNetCliRunnerFactory = (sp) => CreateTestRunnerWithPromptBackchannel(promptBackchannel);
        });

        services.AddSingleton<IInteractionService>(consoleService);

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        // Act
        var result = command.Parse("publish");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(0, exitCode);

        // Verify the prompt was received and response was sent
        Assert.Single(promptBackchannel.ReceivedPrompts);
        var receivedPrompt = promptBackchannel.ReceivedPrompts[0];
        Assert.Equal("text-prompt-1", receivedPrompt.PromptId);
        Assert.Equal("Environment Name", receivedPrompt.Inputs[0].Label);
        Assert.Equal(InputTypes.Text, receivedPrompt.Inputs[0].InputType);

        // Verify the correct response was sent back
        Assert.Single(promptBackchannel.CompletedPrompts);
        var completedPrompt = promptBackchannel.CompletedPrompts[0];
        Assert.Equal("text-prompt-1", completedPrompt.PromptId);
        Assert.Equal("production", completedPrompt.Answers[0].Value);
    }

    [Fact]
    public async Task PublishCommand_SecretTextPrompt_SendsCorrectKeyPresses()
    {
        // Arrange
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var promptBackchannel = new TestPromptBackchannel();
        var consoleService = new TestInteractionService();

        // Set up the prompt that will be sent from AppHost
        promptBackchannel.AddPrompt("secret-prompt-1", "Database Password", InputTypes.SecretText, "Enter secure password:", isRequired: true);

        // Set up the expected user response
        consoleService.SetupStringPromptResponse("SecurePassword123!");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();
            options.DotNetCliRunnerFactory = (sp) => CreateTestRunnerWithPromptBackchannel(promptBackchannel);
        });

        services.AddSingleton<IInteractionService>(consoleService);

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        // Act
        var result = command.Parse("publish");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(0, exitCode);

        // Verify the secret prompt was handled correctly
        Assert.Single(promptBackchannel.ReceivedPrompts);
        var receivedPrompt = promptBackchannel.ReceivedPrompts[0];
        Assert.Equal("secret-prompt-1", receivedPrompt.PromptId);
        Assert.Equal("Database Password", receivedPrompt.Inputs[0].Label);
        Assert.Equal(InputTypes.SecretText, receivedPrompt.Inputs[0].InputType);

        // Verify the correct response was sent back
        Assert.Single(promptBackchannel.CompletedPrompts);
        var completedPrompt = promptBackchannel.CompletedPrompts[0];
        Assert.Equal("secret-prompt-1", completedPrompt.PromptId);
        Assert.Equal("SecurePassword123!", completedPrompt.Answers[0].Value);
    }

    [Fact]
    public async Task PublishCommand_ChoicePrompt_SendsCorrectSelection()
    {
        // Arrange
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var promptBackchannel = new TestPromptBackchannel();
        var consoleService = new TestInteractionService();

        // Set up the choice prompt with options
        var options = new List<KeyValuePair<string, string>>
        {
            new("us-west-2", "US West (Oregon)"),
            new("us-east-1", "US East (N. Virginia)"),
            new("eu-central-1", "Europe (Frankfurt)")
        };
        promptBackchannel.AddPrompt("choice-prompt-1", "Deployment Region", InputTypes.Choice, "Select region:", isRequired: true, options: options);

        // Set up the expected user selection (by value)
        consoleService.SetupSelectionResponse("US East (N. Virginia)");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();
            options.DotNetCliRunnerFactory = (sp) => CreateTestRunnerWithPromptBackchannel(promptBackchannel);
        });

        services.AddSingleton<IInteractionService>(consoleService);

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        // Act
        var result = command.Parse("publish");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(0, exitCode);

        // Verify the choice prompt was received correctly
        Assert.Single(promptBackchannel.ReceivedPrompts);
        var receivedPrompt = promptBackchannel.ReceivedPrompts[0];
        Assert.Equal("choice-prompt-1", receivedPrompt.PromptId);
        Assert.Equal("Deployment Region", receivedPrompt.Inputs[0].Label);
        Assert.Equal(InputTypes.Choice, receivedPrompt.Inputs[0].InputType);
        Assert.Equal(3, receivedPrompt.Inputs[0].Options?.Count);

        // Verify the correct selection was sent back
        Assert.Single(promptBackchannel.CompletedPrompts);
        var completedPrompt = promptBackchannel.CompletedPrompts[0];
        Assert.Equal("choice-prompt-1", completedPrompt.PromptId);
        Assert.Equal("us-east-1", completedPrompt.Answers[0].Value);
    }

    [Fact]
    public async Task PublishCommand_BooleanPrompt_SendsCorrectAnswer()
    {
        // Arrange
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var promptBackchannel = new TestPromptBackchannel();
        var consoleService = new TestInteractionService();

        // Set up the boolean prompt
        promptBackchannel.AddPrompt("bool-prompt-1", "Enable Verbose Logging", InputTypes.Boolean, "Enable verbose logging?", isRequired: false);

        // Set up the expected user response
        consoleService.SetupBooleanResponse(true);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();
            options.DotNetCliRunnerFactory = (sp) => CreateTestRunnerWithPromptBackchannel(promptBackchannel);
        });

        services.AddSingleton<IInteractionService>(consoleService);

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        // Act
        var result = command.Parse("publish");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(0, exitCode);

        // Verify the boolean prompt was handled
        Assert.Single(promptBackchannel.ReceivedPrompts);
        var receivedPrompt = promptBackchannel.ReceivedPrompts[0];
        Assert.Equal("bool-prompt-1", receivedPrompt.PromptId);
        Assert.Equal("Enable Verbose Logging", receivedPrompt.Inputs[0].Label);
        Assert.Equal(InputTypes.Boolean, receivedPrompt.Inputs[0].InputType);

        // Verify the correct boolean response was sent back
        Assert.Single(promptBackchannel.CompletedPrompts);
        var completedPrompt = promptBackchannel.CompletedPrompts[0];
        Assert.Equal("bool-prompt-1", completedPrompt.PromptId);
        Assert.Equal("true", completedPrompt.Answers[0].Value);
    }

    [Fact]
    public async Task PublishCommand_NumberPrompt_SendsCorrectNumericValue()
    {
        // Arrange
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var promptBackchannel = new TestPromptBackchannel();
        var consoleService = new TestInteractionService();

        // Set up the number prompt
        promptBackchannel.AddPrompt("number-prompt-1", "Instance Count", InputTypes.Number, "Enter number of instances:", isRequired: true);

        // Set up the expected user response
        consoleService.SetupStringPromptResponse("3");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();
            options.DotNetCliRunnerFactory = (sp) => CreateTestRunnerWithPromptBackchannel(promptBackchannel);
        });

        services.AddSingleton<IInteractionService>(consoleService);

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        // Act
        var result = command.Parse("publish");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(0, exitCode);

        // Verify the number prompt was handled
        Assert.Single(promptBackchannel.ReceivedPrompts);
        var receivedPrompt = promptBackchannel.ReceivedPrompts[0];
        Assert.Equal("number-prompt-1", receivedPrompt.PromptId);
        Assert.Equal("Instance Count", receivedPrompt.Inputs[0].Label);
        Assert.Equal(InputTypes.Number, receivedPrompt.Inputs[0].InputType);

        // Verify the correct numeric response was sent back
        Assert.Single(promptBackchannel.CompletedPrompts);
        var completedPrompt = promptBackchannel.CompletedPrompts[0];
        Assert.Equal("number-prompt-1", completedPrompt.PromptId);
        Assert.Equal("3", completedPrompt.Answers[0].Value);
    }

    [Fact]
    public async Task PublishCommand_FilePrompt_RejectsMissingPathAndSendsFileMetadata()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var selectedFile = Path.Combine(workspace.WorkspaceRoot.FullName, "artifact.zip");
        await File.WriteAllTextAsync(selectedFile, "artifact");

        var missingFile = Path.Combine(workspace.WorkspaceRoot.FullName, "missing.zip");
        var relativeMissingFile = Path.GetRelativePath(Directory.GetCurrentDirectory(), missingFile);
        var relativeSelectedFile = Path.GetRelativePath(Directory.GetCurrentDirectory(), selectedFile);
        var promptBackchannel = new TestPromptBackchannel();
        var consoleService = new TestInteractionService();

        promptBackchannel.AddPrompt("1", "Artifact", InputTypes.File, "Select artifact:", isRequired: true);
        consoleService.SetupSequentialResponses(
            (relativeMissingFile, ResponseType.String),
            (relativeSelectedFile, ResponseType.String));

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();
            options.DotNetCliRunnerFactory = (sp) => CreateTestRunnerWithPromptBackchannel(promptBackchannel);
        });

        services.AddSingleton<IInteractionService>(consoleService);

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        var result = command.Parse("publish");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.Single(consoleService.FilePathPromptCalls);
        Assert.Empty(consoleService.StringPromptCalls);
        Assert.Equal("File does not exist.", Assert.Single(consoleService.ValidationFailures));

        var completedPrompt = Assert.Single(promptBackchannel.CompletedPrompts);
        var answer = Assert.Single(completedPrompt.Answers);
        Assert.NotNull(answer.Value);
        Assert.Contains("\"Name\":\"artifact.zip\"", answer.Value);
    }

    [Fact]
    public async Task PublishCommand_FilePrompt_TreatsOptionalWhitespaceAsEmpty()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var promptBackchannel = new TestPromptBackchannel();
        var consoleService = new TestInteractionService();

        promptBackchannel.AddPrompt("1", "Artifact", InputTypes.File, "Select artifact:", isRequired: false);
        consoleService.SetupStringPromptResponse("   ");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();
            options.DotNetCliRunnerFactory = (sp) => CreateTestRunnerWithPromptBackchannel(promptBackchannel);
        });

        services.AddSingleton<IInteractionService>(consoleService);

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        var result = command.Parse("publish");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);

        var completedPrompt = Assert.Single(promptBackchannel.CompletedPrompts);
        var answer = Assert.Single(completedPrompt.Answers);
        Assert.Empty(answer.Value!);
    }

    [Fact]
    public async Task PublishCommand_MultiplePrompts_HandlesSequentialInteractions()
    {
        // Arrange
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var promptBackchannel = new TestPromptBackchannel();
        var consoleService = new TestInteractionService();

        // Set up multiple prompts that will be sent in sequence
        promptBackchannel.AddPrompt("text-prompt-1", "Application Name", InputTypes.Text, "Enter app name:", isRequired: true);
        promptBackchannel.AddPrompt("choice-prompt-1", "Environment", InputTypes.Choice, "Select environment:", isRequired: true,
            options:
            [
                new("dev", "Development"),
                new("staging", "Staging"),
                new("prod", "Production")
            ]);
        promptBackchannel.AddPrompt("bool-prompt-1", "Create Backup", InputTypes.Boolean, "Create backup?", isRequired: false);

        // Set up the expected user responses in order
        consoleService.SetupSequentialResponses(
            ("MyTestApp", ResponseType.String),
            ("Production", ResponseType.Selection),
            ("true", ResponseType.Boolean)
        );

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();
            options.DotNetCliRunnerFactory = (sp) => CreateTestRunnerWithPromptBackchannel(promptBackchannel);
        });

        services.AddSingleton<IInteractionService>(consoleService);

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        // Act
        var result = command.Parse("publish");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(0, exitCode);

        // Verify all prompts were received in the correct order
        Assert.Equal(3, promptBackchannel.ReceivedPrompts.Count);

        var textPrompt = promptBackchannel.ReceivedPrompts[0];
        Assert.Equal("text-prompt-1", textPrompt.PromptId);
        Assert.Equal("Application Name", textPrompt.Inputs[0].Label);
        Assert.Equal(InputTypes.Text, textPrompt.Inputs[0].InputType);

        var choicePrompt = promptBackchannel.ReceivedPrompts[1];
        Assert.Equal("choice-prompt-1", choicePrompt.PromptId);
        Assert.Equal("Environment", choicePrompt.Inputs[0].Label);
        Assert.Equal(InputTypes.Choice, choicePrompt.Inputs[0].InputType);

        var boolPrompt = promptBackchannel.ReceivedPrompts[2];
        Assert.Equal("bool-prompt-1", boolPrompt.PromptId);
        Assert.Equal("Create Backup", boolPrompt.Inputs[0].Label);
        Assert.Equal(InputTypes.Boolean, boolPrompt.Inputs[0].InputType);

        // Verify all responses were sent back correctly
        Assert.Equal(3, promptBackchannel.CompletedPrompts.Count);

        Assert.Equal("text-prompt-1", promptBackchannel.CompletedPrompts[0].PromptId);
        Assert.Equal("MyTestApp", promptBackchannel.CompletedPrompts[0].Answers[0].Value);

        Assert.Equal("choice-prompt-1", promptBackchannel.CompletedPrompts[1].PromptId);
        Assert.Equal("prod", promptBackchannel.CompletedPrompts[1].Answers[0].Value);

        Assert.Equal("bool-prompt-1", promptBackchannel.CompletedPrompts[2].PromptId);
        Assert.Equal("true", promptBackchannel.CompletedPrompts[2].Answers[0].Value);
    }

    [Fact]
    public async Task PublishCommand_SinglePromptWithMultipleInputs_HandlesAllInputs()
    {
        // Arrange
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var promptBackchannel = new TestPromptBackchannel();
        var consoleService = new TestInteractionService();

        // Set up a single prompt with multiple inputs
        promptBackchannel.AddMultiInputPrompt("multi-input-prompt-1", "Configuration Setup", "Please provide the following details:",
            [
                new("database-connection", "Database Connection String", InputTypes.Text, true, null),
                new("api-key", "API Key", InputTypes.SecretText, true, null),
                new("environment", "Environment", InputTypes.Choice, true,
                [
                    new("dev", "Development"),
                    new("staging", "Staging"),
                    new("prod", "Production")
                ]),
                new("enable-logging", "Enable Logging", InputTypes.Boolean, false, null)
            ]);

        // Set up the expected user responses for all inputs
        consoleService.SetupSequentialResponses(
            ("Server=localhost;Database=MyApp;", ResponseType.String),
            ("secret-api-key-12345", ResponseType.String),
            ("Staging", ResponseType.Selection),
            ("true", ResponseType.Boolean)
        );

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();
            options.DotNetCliRunnerFactory = (sp) => CreateTestRunnerWithPromptBackchannel(promptBackchannel);
        });

        services.AddSingleton<IInteractionService>(consoleService);

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        // Act
        var result = command.Parse("publish");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(0, exitCode);

        // Verify that a single prompt with multiple inputs was received
        Assert.Single(promptBackchannel.ReceivedPrompts);
        var receivedPrompt = promptBackchannel.ReceivedPrompts[0];
        Assert.Equal("multi-input-prompt-1", receivedPrompt.PromptId);
        Assert.Equal("Please provide the following details:", receivedPrompt.Message);
        Assert.Equal(4, receivedPrompt.Inputs.Count);

        // Verify each input was configured correctly
        Assert.Equal("Database Connection String", receivedPrompt.Inputs[0].Label);
        Assert.Equal(InputTypes.Text, receivedPrompt.Inputs[0].InputType);
        Assert.True(receivedPrompt.Inputs[0].IsRequired);

        Assert.Equal("API Key", receivedPrompt.Inputs[1].Label);
        Assert.Equal(InputTypes.SecretText, receivedPrompt.Inputs[1].InputType);
        Assert.True(receivedPrompt.Inputs[1].IsRequired);

        Assert.Equal("Environment", receivedPrompt.Inputs[2].Label);
        Assert.Equal(InputTypes.Choice, receivedPrompt.Inputs[2].InputType);
        Assert.True(receivedPrompt.Inputs[2].IsRequired);
        Assert.Equal(3, receivedPrompt.Inputs[2].Options?.Count);

        Assert.Equal("Enable Logging", receivedPrompt.Inputs[3].Label);
        Assert.Equal(InputTypes.Boolean, receivedPrompt.Inputs[3].InputType);
        Assert.False(receivedPrompt.Inputs[3].IsRequired);

        // Verify that all responses were sent back correctly as a single array
        Assert.Single(promptBackchannel.CompletedPrompts);
        var completedPrompt = promptBackchannel.CompletedPrompts[0];
        Assert.Equal("multi-input-prompt-1", completedPrompt.PromptId);
        Assert.Equal(4, completedPrompt.Answers.Length);
        Assert.Equal("Server=localhost;Database=MyApp;", completedPrompt.Answers[0].Value);
        Assert.Equal("secret-api-key-12345", completedPrompt.Answers[1].Value);
        Assert.Equal("staging", completedPrompt.Answers[2].Value);
        Assert.Equal("true", completedPrompt.Answers[3].Value);
    }

    [Fact]
    public async Task PublishCommand_TextInputWithDefaultValue_UsesDefaultCorrectly()
    {
        // Arrange
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var promptBackchannel = new TestPromptBackchannel();
        var consoleService = new TestInteractionService();

        // Set up the prompt with a default value
        promptBackchannel.AddPrompt("text-prompt-1", "Environment Name", InputTypes.Text, "Enter environment name:", isRequired: true, defaultValue: "development");

        // Set up the expected user response (they accept the default by providing the same value)
        consoleService.SetupStringPromptResponse("development");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();
            options.DotNetCliRunnerFactory = (sp) => CreateTestRunnerWithPromptBackchannel(promptBackchannel);
        });

        services.AddSingleton<IInteractionService>(consoleService);

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        // Act
        var result = command.Parse("publish");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(0, exitCode);

        // Verify the prompt was handled correctly and includes the default value
        Assert.Single(promptBackchannel.ReceivedPrompts);
        var receivedPrompt = promptBackchannel.ReceivedPrompts[0];
        Assert.Equal("text-prompt-1", receivedPrompt.PromptId);
        Assert.Equal("Environment Name", receivedPrompt.Inputs[0].Label);
        Assert.Equal(InputTypes.Text, receivedPrompt.Inputs[0].InputType);
        Assert.Equal("development", receivedPrompt.Inputs[0].Value); // Check that the default value is present

        // Verify the correct response was sent back
        Assert.Single(promptBackchannel.CompletedPrompts);
        var completedPrompt = promptBackchannel.CompletedPrompts[0];
        Assert.Equal("text-prompt-1", completedPrompt.PromptId);
        Assert.Equal("development", completedPrompt.Answers[0].Value);

        // Verify that the PromptForStringAsync was called with the default value
        var promptCalls = consoleService.StringPromptCalls;
        Assert.Single(promptCalls);
        Assert.Equal("development", promptCalls[0].DefaultValue); // This verifies that our change works
    }

    [Fact]
    public async Task PublishCommand_TextInputWithValidationErrors_UsesValidationErrorsCorrectly()
    {
        // Arrange
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var promptBackchannel = new TestPromptBackchannel();
        var consoleService = new TestInteractionService();

        // Set up the prompt with a default value
        promptBackchannel.AddPrompt("text-prompt-1", "Environment Name", InputTypes.Text, "Enter environment name:", isRequired: true, defaultValue: "de", validationErrors: ["Environment name must be at least 3 characters long."]);

        // Set up the expected user response (they accept the default by providing the same value)
        consoleService.SetupStringPromptResponse("development");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();
            options.DotNetCliRunnerFactory = (sp) => CreateTestRunnerWithPromptBackchannel(promptBackchannel);
        });

        services.AddSingleton<IInteractionService>(consoleService);

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        // Act
        var result = command.Parse("publish");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(0, exitCode);

        // Verify the prompt was handled correctly and includes the default value
        Assert.Single(promptBackchannel.ReceivedPrompts);
        var receivedPrompt = promptBackchannel.ReceivedPrompts[0];
        Assert.Equal("text-prompt-1", receivedPrompt.PromptId);
        Assert.Equal("Environment Name", receivedPrompt.Inputs[0].Label);
        Assert.Equal(InputTypes.Text, receivedPrompt.Inputs[0].InputType);
        Assert.Equal("de", receivedPrompt.Inputs[0].Value); // Check that the previous value is present
        Assert.Collection(receivedPrompt.Inputs[0].ValidationErrors ?? [],
            e => Assert.Equal("Environment name must be at least 3 characters long.", e)); // Check that validations errors are present

        // Verify the correct response was sent back
        Assert.Single(promptBackchannel.CompletedPrompts);
        var completedPrompt = promptBackchannel.CompletedPrompts[0];
        Assert.Equal("text-prompt-1", completedPrompt.PromptId);
        Assert.Equal("development", completedPrompt.Answers[0].Value);

        // Verify that the PromptForStringAsync was called with the default value
        var promptCalls = consoleService.StringPromptCalls;
        Assert.Single(promptCalls);
        var displayedError = Assert.Single(consoleService.DisplayedErrors);
        Assert.Equal("Environment name must be at least 3 characters long.", displayedError);
    }

    [Fact]
    public async Task PublishCommand_MarkdownPromptText_ConvertsToSpectreMarkup()
    {
        // Arrange
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var promptBackchannel = new TestPromptBackchannel();
        var consoleService = new TestInteractionService();

        // Set up the prompt with markdown in the activity status text
        promptBackchannel.AddPrompt("markdown-prompt-1", "Config Value", InputTypes.Text, "**Enter** the `config` value for [Azure Portal](https://portal.azure.com):", isRequired: true);

        // Set up the expected user response
        consoleService.SetupStringPromptResponse("test-value");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();
            options.DotNetCliRunnerFactory = (sp) => CreateTestRunnerWithPromptBackchannel(promptBackchannel);
        });

        services.AddSingleton<IInteractionService>(consoleService);

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        // Act
        var result = command.Parse("publish");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(0, exitCode);

        // Verify the prompt was received
        Assert.Single(promptBackchannel.ReceivedPrompts);

        // Verify that the prompt text was converted from markdown to Spectre markup
        var promptCalls = consoleService.StringPromptCalls;
        Assert.Single(promptCalls);
        var promptCall = promptCalls[0];

        // For single-input prompts, both StatusText (as header) and Label (as prompt) should be shown
        // The markdown "**Enter** the `config` value for [Azure Portal](https://portal.azure.com):"
        // should be converted to Spectre markup preserving both link text and URL
        var expectedSpectreMarkup = "[bold][bold]Enter[/] the [grey][bold]config[/][/] value for [cyan][link=https://portal.azure.com]Azure Portal[/][/]:[/]\nConfig Value: ";
        Assert.Equal(expectedSpectreMarkup, promptCall.PromptText);
    }

    private static TestDotNetCliRunner CreateTestRunnerWithPromptBackchannel(TestPromptBackchannel promptBackchannel) =>
        CreateTestRunnerWithPromptBackchannel(promptBackchannel, waitForCompletion: true);

    private static TestDotNetCliRunner CreateTestRunnerWithPromptBackchannel(TestPromptBackchannel promptBackchannel, bool waitForCompletion)
    {
        var runner = new TestDotNetCliRunner();

        // Simulate successful build
        runner.BuildAsyncCallback = (projectFile, noRestore, options, cancellationToken) => 0;

        // Simulate compatible app host
        runner.GetAppHostInformationAsyncCallback = (projectFile, options, cancellationToken) =>
        {
            return (0, true, VersionHelper.GetDefaultTemplateVersion());
        };

        // Simulate successful app host run with the prompt backchannel
        runner.RunAsyncCallback = async (projectFile, watch, noBuild, noRestore, args, env, backchannelCompletionSource, options, cancellationToken) =>
        {
            backchannelCompletionSource?.SetResult(promptBackchannel);
            if (waitForCompletion)
            {
                await promptBackchannel.WaitForCompletion().DefaultTimeout();
            }
            return 0;
        };

        return runner;
    }

    [Fact]
    public async Task PublishCommand_DebugMode_HandlesPromptsWithoutProgressUI()
    {
        // Arrange
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var promptBackchannel = new TestPromptBackchannel();
        var consoleService = new TestInteractionService();

        // Set up the prompt that will be sent from AppHost
        promptBackchannel.AddPrompt("debug-prompt-1", "Environment Name", InputTypes.Text, "Enter environment name:", isRequired: true);

        // Set up the expected user response
        consoleService.SetupStringPromptResponse("debug-env");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();
            options.DotNetCliRunnerFactory = (sp) => CreateTestRunnerWithPromptBackchannel(promptBackchannel);
        });

        services.AddSingleton<IInteractionService>(consoleService);

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        // Act - use the --debug flag
        var result = command.Parse("publish --debug");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(0, exitCode);

        // Verify the prompt was still handled correctly in debug mode
        Assert.Single(promptBackchannel.ReceivedPrompts);
        var receivedPrompt = promptBackchannel.ReceivedPrompts[0];
        Assert.Equal("debug-prompt-1", receivedPrompt.PromptId);

        // Verify the response was sent back
        Assert.Single(promptBackchannel.CompletedPrompts);
        var completedPrompt = promptBackchannel.CompletedPrompts[0];
        Assert.Equal("debug-prompt-1", completedPrompt.PromptId);
        Assert.Equal("debug-env", completedPrompt.Answers[0].Value);
    }

    [Fact]
    public async Task PublishCommand_SingleInputPrompt_ShowsBothStatusTextAndLabel()
    {
        // Arrange
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var promptBackchannel = new TestPromptBackchannel();
        var consoleService = new TestInteractionService();

        // Set up a single-input prompt where StatusText and Label are different
        promptBackchannel.AddPrompt("status-label-prompt", "Target Region", InputTypes.Text, "Configure deployment target", isRequired: true);

        // Set up the expected user response
        consoleService.SetupStringPromptResponse("us-west-2");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();
            options.DotNetCliRunnerFactory = (sp) => CreateTestRunnerWithPromptBackchannel(promptBackchannel);
        });

        services.AddSingleton<IInteractionService>(consoleService);

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        // Act
        var result = command.Parse("publish");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(0, exitCode);

        // Verify the prompt text contains both StatusText (as header) and Label (as prompt)
        var promptCalls = consoleService.StringPromptCalls;
        Assert.Single(promptCalls);
        var promptCall = promptCalls[0];

        // Should show: [bold]Configure deployment target[/]\nTarget Region: 
        Assert.Contains("[bold]Configure deployment target[/]", promptCall.PromptText);
        Assert.Contains("Target Region: ", promptCall.PromptText);
        Assert.Contains("\n", promptCall.PromptText);
    }

    [Fact]
    public async Task PublishCommand_SingleInputPrompt_WhenStatusTextEqualsLabel_ShowsOnlyOnce()
    {
        // Arrange
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var promptBackchannel = new TestPromptBackchannel();
        var consoleService = new TestInteractionService();

        // Set up a single-input prompt where StatusText and Label are the same
        promptBackchannel.AddPrompt("duplicate-prompt", "Environment Name", InputTypes.Text, "Environment Name", isRequired: true);

        // Set up the expected user response
        consoleService.SetupStringPromptResponse("production");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();
            options.DotNetCliRunnerFactory = (sp) => CreateTestRunnerWithPromptBackchannel(promptBackchannel);
        });

        services.AddSingleton<IInteractionService>(consoleService);

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        // Act
        var result = command.Parse("publish");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(0, exitCode);

        // Verify the prompt text shows the label only once (in bold, no duplication)
        var promptCalls = consoleService.StringPromptCalls;
        Assert.Single(promptCalls);
        var promptCall = promptCalls[0];

        // Should show: [bold]Environment Name[/]
        Assert.Equal("[bold]Environment Name[/]", promptCall.PromptText);
    }

    [Fact]
    public async Task PublishCommand_FilePrompt_RejectsOversizedFileAndRePrompts()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        // Create a file that exceeds the max size (maxFileSize = 10 bytes)
        var oversizedFile = Path.Combine(workspace.WorkspaceRoot.FullName, "large.bin");
        await File.WriteAllTextAsync(oversizedFile, new string('x', 100));

        var validFile = Path.Combine(workspace.WorkspaceRoot.FullName, "small.bin");
        await File.WriteAllTextAsync(validFile, "ok");

        var relativeOversized = Path.GetRelativePath(Directory.GetCurrentDirectory(), oversizedFile);
        var relativeValid = Path.GetRelativePath(Directory.GetCurrentDirectory(), validFile);

        var promptBackchannel = new TestPromptBackchannel();
        var consoleService = new TestInteractionService();

        promptBackchannel.AddPrompt("1", "Upload", InputTypes.File, "Select file:", isRequired: true, maxFileSize: 10);
        consoleService.SetupSequentialResponses(
            (relativeOversized, ResponseType.String),
            (relativeValid, ResponseType.String));

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();
            options.DotNetCliRunnerFactory = (sp) => CreateTestRunnerWithPromptBackchannel(promptBackchannel);
        });

        services.AddSingleton<IInteractionService>(consoleService);

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        var result = command.Parse("publish");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.Single(consoleService.FilePathPromptCalls);
        var validationError = Assert.Single(consoleService.ValidationFailures);
        Assert.Equal("'large.bin' exceeds the maximum size of 10 B.", validationError);

        var completedPrompt = Assert.Single(promptBackchannel.CompletedPrompts);
        var answer = Assert.Single(completedPrompt.Answers);
        Assert.Equal("[{\"Id\":\"testfileid0000000000000000000000\",\"Name\":\"small.bin\"}]", answer.Value);
    }

    [Fact]
    public async Task PublishCommand_FilePrompt_RejectsWrongExtensionAndRePrompts()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var wrongExtFile = Path.Combine(workspace.WorkspaceRoot.FullName, "cert.txt");
        await File.WriteAllTextAsync(wrongExtFile, "not a pem");

        var correctFile = Path.Combine(workspace.WorkspaceRoot.FullName, "cert.pem");
        await File.WriteAllTextAsync(correctFile, "pem content");

        var relativeWrong = Path.GetRelativePath(Directory.GetCurrentDirectory(), wrongExtFile);
        var relativeCorrect = Path.GetRelativePath(Directory.GetCurrentDirectory(), correctFile);

        var promptBackchannel = new TestPromptBackchannel();
        var consoleService = new TestInteractionService();

        promptBackchannel.AddPrompt("1", "Certificate", InputTypes.File, "Select certificate:", isRequired: true, fileFilter: ".pem,.crt");
        consoleService.SetupSequentialResponses(
            (relativeWrong, ResponseType.String),
            (relativeCorrect, ResponseType.String));

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();
            options.DotNetCliRunnerFactory = (sp) => CreateTestRunnerWithPromptBackchannel(promptBackchannel);
        });

        services.AddSingleton<IInteractionService>(consoleService);

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        var result = command.Parse("publish");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.Single(consoleService.FilePathPromptCalls);
        var validationError = Assert.Single(consoleService.ValidationFailures);
        Assert.Equal("'cert.txt' does not match the accepted file types (.pem,.crt).", validationError);

        var completedPrompt = Assert.Single(promptBackchannel.CompletedPrompts);
        var answer = Assert.Single(completedPrompt.Answers);
        Assert.Equal("[{\"Id\":\"testfileid0000000000000000000000\",\"Name\":\"cert.pem\"}]", answer.Value);
    }

    [Fact]
    public async Task PublishCommand_FilePrompt_SuccessfulUpload()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var validFile = Path.Combine(workspace.WorkspaceRoot.FullName, "deploy.zip");
        await File.WriteAllTextAsync(validFile, "zip content");

        var relativePath = Path.GetRelativePath(Directory.GetCurrentDirectory(), validFile);

        var promptBackchannel = new TestPromptBackchannel();
        var consoleService = new TestInteractionService();

        promptBackchannel.AddPrompt("1", "Package", InputTypes.File, "Select package:", isRequired: true, maxFileSize: 1024, fileFilter: ".zip,.tar.gz");
        consoleService.SetupStringPromptResponse(relativePath);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();
            options.DotNetCliRunnerFactory = (sp) => CreateTestRunnerWithPromptBackchannel(promptBackchannel);
        });

        services.AddSingleton<IInteractionService>(consoleService);

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        var result = command.Parse("publish");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.Empty(consoleService.ValidationFailures);

        var filePromptCall = Assert.Single(consoleService.FilePathPromptCalls);
        Assert.Equal("[bold]Select package:[/]\nPackage: ", filePromptCall.PromptText);

        var (uploadedFilePath, uploadedFileName, interactionId, inputName) = Assert.Single(promptBackchannel.UploadedFiles);
        Assert.Equal(Path.GetFullPath(validFile), uploadedFilePath);
        Assert.Equal("deploy.zip", uploadedFileName);
        Assert.Equal(1, interactionId);
        Assert.Equal("1", inputName);

        var completedPrompt = Assert.Single(promptBackchannel.CompletedPrompts);
        var answer = Assert.Single(completedPrompt.Answers);
        Assert.Equal("[{\"Id\":\"testfileid0000000000000000000000\",\"Name\":\"deploy.zip\"}]", answer.Value);
    }

    [Fact]
    public async Task FileInput_CompoundExtension_MatchesFilter()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var validFile = Path.Combine(workspace.WorkspaceRoot.FullName, "archive.tar.gz");
        await File.WriteAllTextAsync(validFile, "gzip content");

        var relativePath = Path.GetRelativePath(Directory.GetCurrentDirectory(), validFile);

        var promptBackchannel = new TestPromptBackchannel();
        var consoleService = new TestInteractionService();

        promptBackchannel.AddPrompt("1", "Archive", InputTypes.File, "Select archive:", isRequired: true, fileFilter: ".tar.gz,.zip");
        consoleService.SetupStringPromptResponse(relativePath);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();
            options.DotNetCliRunnerFactory = (sp) => CreateTestRunnerWithPromptBackchannel(promptBackchannel);
        });

        services.AddSingleton<IInteractionService>(consoleService);

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        var result = command.Parse("publish");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.Empty(consoleService.ValidationFailures);

        var (uploadedFilePath, uploadedFileName, interactionId, inputName) = Assert.Single(promptBackchannel.UploadedFiles);
        Assert.Equal(Path.GetFullPath(validFile), uploadedFilePath);
        Assert.Equal("archive.tar.gz", uploadedFileName);
        Assert.Equal(1, interactionId);
        Assert.Equal("1", inputName);
    }

    [Fact]
    public async Task PublishCommand_UnsupportedInputType_FailsWithError()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var promptBackchannel = new TestPromptBackchannel();
        var consoleService = new TestInteractionService();

        promptBackchannel.AddPrompt("unsupported-prompt-1", "Unknown", "totally-unknown-type", "Answer:", isRequired: true);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();
            options.DotNetCliRunnerFactory = (sp) => CreateTestRunnerWithPromptBackchannel(promptBackchannel);
        });

        services.AddSingleton<IInteractionService>(consoleService);

        using var serviceProvider = services.BuildServiceProvider();
        var command = serviceProvider.GetRequiredService<RootCommand>();

        var result = command.Parse("publish");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.NotEqual(0, exitCode);
        var error = Assert.Single(consoleService.DisplayedErrors);
        Assert.Contains("Unsupported input type: totally-unknown-type", error);
    }
}

// Test implementation of IAppHostCliBackchannel that simulates prompt interactions
internal sealed class TestPromptBackchannel : IAppHostCliBackchannel
{
    private readonly List<PromptData> _promptsToSend = [];
    private readonly TaskCompletionSource _completionSource = new();
    private readonly Dictionary<string, TaskCompletionSource> _promptCompletionSources = new();

    public List<PromptData> ReceivedPrompts { get; } = [];
    public List<PromptCompletion> CompletedPrompts { get; } = [];
    public List<(string FilePath, string FileName, int InteractionId, string InputName)> UploadedFiles { get; } = [];

    public void AddPrompt(string promptId, string label, string inputType, string message, bool isRequired, IReadOnlyList<KeyValuePair<string, string>>? options = null, string? defaultValue = null, IReadOnlyList<string>? validationErrors = null, long? maxFileSize = null, string? fileFilter = null)
    {
        _promptsToSend.Add(new PromptData(promptId, [new PromptInputData(promptId, label, inputType, isRequired, options, defaultValue, validationErrors, maxFileSize, fileFilter)], message));
    }

    public void AddMultiInputPrompt(string promptId, string title, string message, IReadOnlyList<PromptInputData> inputs)
    {
        _promptsToSend.Add(new PromptData(promptId, inputs, message, title));
    }

    public Task WaitForCompletion() => _completionSource.Task;

    public async IAsyncEnumerable<PublishingActivity> GetPublishingActivitiesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var prompt in _promptsToSend)
        {
            ReceivedPrompts.Add(prompt);

            var completionSource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _promptCompletionSources[prompt.PromptId] = completionSource;

            var inputs = prompt.Inputs.Select(input => new PublishingPromptInput
            {
                Name = input.Name,
                Label = input.Label,
                InputType = input.InputType,
                Required = input.IsRequired,
                Options = input.Options,
                Value = input.Value,
                ValidationErrors = input.ValidationErrors,
                MaxFileSize = input.MaxFileSize,
                FileFilter = input.FileFilter
            }).ToList();

            yield return new PublishingActivity
            {
                Type = PublishingActivityTypes.Prompt,
                Data = new PublishingActivityData
                {
                    Id = prompt.PromptId,
                    StatusText = prompt.Inputs.Count > 1
                        ? prompt.Title ?? prompt.Message
                        : prompt.Message,
                    CompletionState = CompletionStates.InProgress,
                    StepId = "publish-step",
                    Inputs = inputs
                }
            };

            await completionSource.Task.WaitAsync(cancellationToken).DefaultTimeout();
        }

        _completionSource.SetResult();
    }

    public Task CompletePromptResponseAsync(string promptId, PublishingPromptInputAnswer[] answers, CancellationToken cancellationToken)
    {
        return CompletePromptResponseCoreAsync(promptId, answers, updateResponse: false);
    }

    public Task UpdatePromptResponseAsync(string promptId, PublishingPromptInputAnswer[] answers, CancellationToken cancellationToken)
    {
        return CompletePromptResponseCoreAsync(promptId, answers, updateResponse: true);
    }

    private Task CompletePromptResponseCoreAsync(string promptId, PublishingPromptInputAnswer[] answers, bool updateResponse)
    {
        CompletedPrompts.Add(new PromptCompletion(promptId, answers, updateResponse));
        if (_promptCompletionSources.TryGetValue(promptId, out var completionSource))
        {
            completionSource.SetResult();
            _promptCompletionSources.Remove(promptId);
        }

        return Task.CompletedTask;
    }

    // Default implementations for other interface methods
    public Task<bool> RequestStopAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    public Task<bool> WaitForTestCompletionAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    public IAsyncEnumerable<TestRunEvent> WatchTestRunAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task NotifyAppHostReadyAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task<DashboardUrlsState> GetDashboardUrlsAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new DashboardUrlsState
        {
            DashboardHealthy = true,
            BaseUrlWithLoginToken = "http://localhost:5000",
            CodespacesUrlWithLoginToken = null
        });

    public async IAsyncEnumerable<BackchannelLogEntry> GetAppHostLogEntriesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask; // Suppress CS1998
        yield break;
    }
    public async IAsyncEnumerable<RpcResourceState> GetResourceStatesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask; // Suppress CS1998
        yield break;
    }
    public Task ConnectAsync(string socketPath, int retryCount, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task ConnectAsync(string socketPath, bool autoReconnect, int retryCount, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task WaitForDisconnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task<string[]> GetCapabilitiesAsync(CancellationToken cancellationToken) => Task.FromResult(new[] { "baseline.v2" });

    public Task<GetPipelineStepsResponse> GetPipelineStepsAsync(string? step, CancellationToken cancellationToken) =>
        Task.FromResult(new GetPipelineStepsResponse { Steps = [] });

    public Task<UploadFileResponse> UploadFileAsync(string filePath, string fileName, int interactionId, string inputName, CancellationToken cancellationToken)
    {
        UploadedFiles.Add((filePath, fileName, interactionId, inputName));
        return Task.FromResult(new UploadFileResponse { FileId = "testfileid0000000000000000000000" });
    }
}

// Data structures for tracking prompts
internal sealed record PromptInputData(string Name, string Label, string InputType, bool IsRequired, IReadOnlyList<KeyValuePair<string, string>>? Options = null, string? Value = null, IReadOnlyList<string>? ValidationErrors = null, long? MaxFileSize = null, string? FileFilter = null);
internal sealed record PromptData(string PromptId, IReadOnlyList<PromptInputData> Inputs, string Message, string? Title = null);
internal sealed record PromptCompletion(string PromptId, PublishingPromptInputAnswer[] Answers, bool UpdateResponse);

// Enhanced TestConsoleInteractionService that tracks interaction types
internal sealed class TestConsoleInteractionServiceWithPromptTracking : IInteractionService
{
    private readonly Queue<(string response, ResponseType type)> _responses = new();
    private bool _shouldCancel;

    public ConsoleOutput Console { get; set; }
    public bool SupportsLinks { get; set; }
    public bool SupportsConfirmationPrompts => true;
    public bool SupportsSelectionPrompts => true;
    public List<StringPromptCall> StringPromptCalls { get; } = [];
    public List<object> SelectionPromptCalls { get; } = []; // Using object to handle generic types
    public List<BooleanPromptCall> BooleanPromptCalls { get; } = [];
    public List<string> DisplayedErrors { get; } = [];

    public void SetupStringPromptResponse(string response) => _responses.Enqueue((response, ResponseType.String));
    public void SetupSelectionResponse(string response) => _responses.Enqueue((response, ResponseType.Selection));
    public void SetupBooleanResponse(bool response) => _responses.Enqueue((response.ToString().ToLower(), ResponseType.Boolean));
    public void SetupCancellationResponse() => _shouldCancel = true;

    public void SetupSequentialResponses(params (string response, ResponseType type)[] responses)
    {
        foreach (var (response, type) in responses)
        {
            _responses.Enqueue((response, type));
        }
    }

    public Task<string> PromptForStringAsync(string promptText, Func<string, ValidationResult>? validator = null, bool isSecret = false, bool required = false, PromptBinding<string?>? binding = null, bool logResponse = true, CancellationToken cancellationToken = default)
    {
        StringPromptCalls.Add(new StringPromptCall(promptText, binding?.DefaultValue, isSecret, required));
        if (_shouldCancel || cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException();
        }

        if (_responses.TryDequeue(out var response))
        {
            return Task.FromResult(response.response);
        }

        return Task.FromResult(binding?.DefaultValue ?? string.Empty);
    }

    public Task<string> PromptForFilePathAsync(string promptText, Func<string, ValidationResult>? validator = null, bool directory = false, bool required = false, PromptBinding<string?>? binding = null, bool retryOnValidationFailure = false, CancellationToken cancellationToken = default)
        => PromptForStringAsync(promptText, validator, isSecret: false, required, binding, cancellationToken: cancellationToken);

    public Task<T> PromptForSelectionAsync<T>(string promptText, IEnumerable<T> choices, Func<T, string> choiceFormatter, PromptBinding<string?>? binding = null, bool echoSelected = true, CancellationToken cancellationToken = default) where T : notnull
    {
        if (_shouldCancel || cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException();
        }

        if (_responses.TryDequeue(out var response))
        {
            // Find the choice that matches the response
            var matchingChoice = choices.FirstOrDefault(c => choiceFormatter(c) == response.response || c.ToString() == response.response);
            if (matchingChoice != null)
            {
                return Task.FromResult(matchingChoice);
            }
        }

        return Task.FromResult(choices.First());
    }

    public Task<IReadOnlyList<T>> PromptForSelectionsAsync<T>(string promptText, IEnumerable<T> choices, Func<T, string> choiceFormatter, IEnumerable<T>? preSelected = null, bool optional = false, PromptBinding<string?>? binding = null, bool echoSelected = true, IEnumerable<T>? bindingChoices = null, CancellationToken cancellationToken = default) where T : notnull
    {
        if (_shouldCancel || cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException();
        }

        _ = _responses.TryDequeue(out _);

        if (preSelected is not null)
        {
            return Task.FromResult<IReadOnlyList<T>>(preSelected.ToList());
        }

        // For simplicity, return all choices in the test
        return Task.FromResult<IReadOnlyList<T>>(choices.ToList());
    }

    public Task<bool> PromptConfirmAsync(string promptText, PromptBinding<bool>? binding = null, CancellationToken cancellationToken = default)
    {
        var defaultValue = binding?.DefaultValue ?? false;
        BooleanPromptCalls.Add(new BooleanPromptCall(promptText, defaultValue));

        if (_shouldCancel || cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException();
        }

        if (_responses.TryDequeue(out var response))
        {
            return Task.FromResult(bool.Parse(response.response));
        }

        return Task.FromResult(defaultValue);
    }

    // Default implementations for other interface methods
    public Task<T> ShowStatusAsync<T>(string statusText, Func<Task<T>> action, KnownEmoji? emoji = null, bool allowMarkup = false, bool showElapsedTime = false) => action();
    public Task<T> ShowDynamicStatusAsync<T>(string initialStatusText, Func<UpdateStatus, bool, Task<T>> action, KnownEmoji? emoji = null, bool showElapsedTime = false) => action((_, _) => { }, false);
    public void ShowStatus(string statusText, Action action, KnownEmoji? emoji = null, bool allowMarkup = false) => action();
    public int DisplayIncompatibleVersionError(AppHostIncompatibleException ex, string appHostHostingVersion) => 0;
    public void DisplayError(string errorMessage, bool allowMarkup = false) => DisplayedErrors.Add(errorMessage);
    public void DisplayWarning(string message, bool allowMarkup = false, ConsoleOutput? consoleOverride = null) { }
    public void DisplayMessage(KnownEmoji emoji, string message, bool allowMarkup = false, ConsoleOutput? consoleOverride = null) { }
    public void DisplaySuccess(string message, bool allowMarkup = false) { }
    public void DisplaySubtleMessage(string message, bool allowMarkup = false) { }
    public void DisplayLines(IEnumerable<(OutputLineStream Stream, string Line)> lines) { }
    public void DisplayCancellationMessage(string? message = null, ConsoleOutput? consoleOverride = null) { }
    public void DisplayEmptyLine() { }
    public void DisplayPlainText(string text) { }
    public void DisplayRawText(string text, ConsoleOutput? consoleOverride = null) { }
    public void DisplayMarkdown(string markdown, ConsoleOutput? consoleOverride = null, int? maxWidth = null) { }
    public void DisplayMarkupLine(string markup, bool expandEmoji = true) { }

    public void DisplayVersionUpdateNotification(string newerVersion, string? updateCommand = null) { }

    public void DisplayRenderable(IRenderable renderable) { }
    public Task DisplayLiveAsync(IRenderable initialRenderable, Func<Action<IRenderable>, Task> callback) => callback(_ => { });

    public void WriteConsoleLog(string message, int? lineNumber = null, string? type = null, bool isErrorMessage = false)
    {
        var messageType = isErrorMessage ? "error" : "info";
        System.Console.WriteLine($"#{lineNumber} [{messageType}] {message}");
    }
}

// Input type constants that match the Aspire CLI implementation
internal static class InputTypes
{
    public const string Text = "text";
    public const string SecretText = "secret-text";
    public const string Choice = "choice";
    public const string Boolean = "boolean";
    public const string Number = "number";
    public const string File = "File";
}
