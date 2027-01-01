// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.Azure.Provisioning.Internal;
using Aspire.Hosting.Dcp.Process;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;

namespace Aspire.Hosting.Azure.Tests;

public class BicepCliCompilerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompileBicepToArmAsync_Success_LogsDiagnosticsWithoutChangingStdout(bool standalone)
    {
        const string bicepFile = "my templates/main.bicep";
        const string armJson = """{"resources":[]}""";
        const string diagnostic = "main.bicep(1,1) : Warning no-unused-params: Parameter is declared but never used.";
        var sink = new TestSink();
        var runner = new MockProcessRunner
        {
            OnRun = spec =>
            {
                Assert.Equal(standalone ? "bicep" : "az", spec.ExecutablePath);
                Assert.Equal(standalone
                    ? $"build \"{bicepFile}\" --stdout"
                    : $"bicep build --file \"{bicepFile}\" --stdout", spec.Arguments);
                if (standalone)
                {
                    Assert.Empty(spec.EnvironmentVariables);
                }
                else
                {
                    var setting = Assert.Single(spec.EnvironmentVariables);
                    Assert.Equal("AZURE_BICEP_CHECK_VERSION", setting.Key);
                    Assert.Equal("false", setting.Value);
                }

                spec.OnOutputData!(armJson);
                spec.OnErrorData!(diagnostic);
                spec.OnErrorData!("Another compiler diagnostic.");
            }
        };
        var compiler = CreateCompiler(sink, runner, command => standalone || command == "az" ? command : null);

        var result = await compiler.CompileBicepToArmAsync(bicepFile);

        Assert.Equal(armJson + Environment.NewLine, result);
        var warning = Assert.Single(sink.Writes, w => w.LogLevel >= LogLevel.Warning);
        Assert.Equal(LogLevel.Warning, warning.LogLevel);
        Assert.Equal($"Bicep compilation for {bicepFile} succeeded with diagnostics:{Environment.NewLine}{diagnostic}{Environment.NewLine}Another compiler diagnostic.", warning.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" \t")]
    public async Task CompileBicepToArmAsync_SuccessWithoutDiagnostics_DoesNotLogWarning(string? stderr)
    {
        var sink = new TestSink();
        var runner = new MockProcessRunner
        {
            OnRun = spec =>
            {
                if (stderr is not null)
                {
                    spec.OnErrorData!(stderr);
                }
            }
        };
        var compiler = CreateCompiler(sink, runner);

        await compiler.CompileBicepToArmAsync("main.bicep");

        Assert.All(sink.Writes, log => Assert.Equal(LogLevel.Debug, log.LogLevel));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompileBicepToArmAsync_Failure_PreservesErrorWithoutWarning(bool throwOnFailure)
    {
        const string diagnostic = "main.bicep(1,1) : Error BCP009: Expected a literal value.";
        var sink = new TestSink();
        var processException = new InvalidOperationException("Command returned non-zero exit code 1");
        var runner = new MockProcessRunner
        {
            DefaultResult = new ProcessResult(1),
            ProcessFailure = throwOnFailure ? processException : null,
            OnRun = spec => spec.OnErrorData!(diagnostic)
        };
        var compiler = CreateCompiler(sink, runner);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => compiler.CompileBicepToArmAsync("main.bicep"));

        Assert.Equal($"Failed to compile bicep file: main.bicep{Environment.NewLine}{diagnostic}", exception.Message);
        Assert.Same(throwOnFailure ? processException : null, exception.InnerException);
        if (throwOnFailure)
        {
            Assert.All(sink.Writes, log => Assert.Equal(LogLevel.Debug, log.LogLevel));
        }
        else
        {
            var error = Assert.Single(sink.Writes, w => w.LogLevel >= LogLevel.Warning);
            Assert.Equal(LogLevel.Error, error.LogLevel);
            Assert.Equal("Bicep compilation for main.bicep failed with exit code 1.", error.Message);
        }
    }

    private static BicepCliCompiler CreateCompiler(TestSink sink, MockProcessRunner runner, Func<string, string?>? findFullPath = null)
    {
        var logger = new TestLogger<BicepCliCompiler>(new TestLoggerFactory(sink, enabled: true));
        return new BicepCliCompiler(logger, runner, findFullPath ?? (command => command));
    }
}
