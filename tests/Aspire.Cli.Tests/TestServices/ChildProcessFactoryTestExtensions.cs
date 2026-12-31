// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using Aspire.Shared;

namespace Aspire.Cli.Tests.TestServices;

internal static class ChildProcessFactoryTestExtensions
{
    /// <summary>
    /// Creates a child that inherits the filtered parent environment, then applies <paramref name="env"/>.
    /// </summary>
    public static IChildProcess Create(
        this IChildProcessFactory factory,
        string fileName,
        IEnumerable<string> arguments,
        IDictionary<string, string>? env,
        DirectoryInfo workingDirectory,
        ChildProcessOptions options)
        => factory.Create(
            new ProcessStartInfo(fileName, arguments) { WorkingDirectory = workingDirectory.FullName },
            env is null ? options : options with { EnvironmentVariables = new Dictionary<string, string>(env) });
}
