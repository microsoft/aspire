// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.PrDocsCheck;

/// <summary>
/// Shared command-line plumbing for the pr-docs-check file-based apps. Each app's handler is a
/// partial declaration next to the logic it drives (for example <c>RunSignals</c> in Signals.cs),
/// so every app includes only the files it needs and tests can call the handlers in-process.
/// </summary>
internal sealed partial class Cli(TextWriter stdout, TextWriter stderr, Func<string, string?> getEnvironmentVariable, string currentDirectory)
{
    public const int Success = 0;
    public const int Failure = 1;
    public const int Usage = 2;

    // Properties rather than primary-constructor parameters so every partial declaration can use
    // them. Not fields: each app compiles only its own handler, so some go unused (CA1823).
    private TextWriter StandardOutput { get; } = stdout;
    private TextWriter StandardError { get; } = stderr;
    private Func<string, string?> GetEnvironmentVariable { get; } = getEnvironmentVariable;
    private string CurrentDirectory { get; } = currentDirectory;

    public static Cli CreateDefault()
        => new(Console.Out, Console.Error, Environment.GetEnvironmentVariable, Environment.CurrentDirectory);

    /// <summary>Parses <c>--name value</c> and <c>--name=value</c> pairs, rejecting unknown names.</summary>
    private bool TryParseOptions(IReadOnlyList<string> args, string[] known, out Dictionary<string, string> options)
    {
        options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            string? value = null;
            if (name.IndexOf('=') is var separator and > 0 && name.StartsWith("--", StringComparison.Ordinal))
            {
                value = name[(separator + 1)..];
                name = name[..separator];
            }

            if (!known.Contains(name))
            {
                WriteLine(StandardError, $"ERROR: unrecognized argument '{args[i]}'");
                return false;
            }

            if (value is null)
            {
                if (i + 1 >= args.Count)
                {
                    WriteLine(StandardError, $"ERROR: {name} expects a value");
                    return false;
                }

                value = args[++i];
            }

            options[name] = value;
        }

        return true;
    }

    private int UsageError(string usage)
    {
        WriteLine(StandardError, $"usage: {usage}");
        return Usage;
    }

    // Use LF regardless of platform: workflow shells consume this output line by line.
    private static void WriteLine(TextWriter writer, string value) => writer.Write(value + "\n");
}