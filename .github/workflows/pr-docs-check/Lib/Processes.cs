// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Text;

namespace Aspire.PrDocsCheck;

internal sealed record ProcessResult(int ExitCode, byte[] StandardOutput, string StandardError)
{
    public string StandardOutputText => Encoding.UTF8.GetString(StandardOutput);
}

/// <summary>Runs a child process and returns its exit code with captured output.</summary>
internal delegate ProcessResult ProcessRunner(
    string fileName,
    IReadOnlyList<string> arguments,
    string? workingDirectory = null,
    byte[]? standardInput = null,
    IReadOnlyDictionary<string, string>? environment = null);

internal static class Processes
{
    public static ProcessResult Run(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        byte[]? standardInput = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        // Children that take no input get a null stdin (.NET 11 File.OpenNullHandle) so a child
        // that reads stdin, such as `git update-index --stdin` or a restore script, sees EOF
        // immediately instead of blocking on a pipe nobody writes to.
        using var nullInput = standardInput is null ? File.OpenNullHandle() : null;
        var startInfo = new ProcessStartInfo(fileName)
        {
            RedirectStandardInput = standardInput is not null,
            StandardInputHandle = nullInput,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (workingDirectory is not null)
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        if (environment is not null)
        {
            foreach (var (name, value) in environment)
            {
                startInfo.Environment[name] = value;
            }
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start '{fileName}'.");

        if (standardInput is not null)
        {
            process.StandardInput.BaseStream.Write(standardInput);
            process.StandardInput.Close();
        }

        // ReadAllBytes (.NET 11) drains stdout and stderr together on one thread, so a full pipe
        // buffer cannot deadlock the child. stdout stays as bytes because `git show` can emit
        // binary skill assets.
        // https://devblogs.microsoft.com/dotnet/process-api-improvements-in-dotnet-11/
        var (standardOutput, standardError) = process.ReadAllBytes();
        process.WaitForExit();

        return new ProcessResult(process.ExitCode, standardOutput, Encoding.UTF8.GetString(standardError));
    }
}