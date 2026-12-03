// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Resources;

namespace Aspire.Cli.Interaction;

/// <summary>
/// Thrown when a required value cannot be resolved without interactive input.
/// Caught centrally by BaseCommand to return a standard exit code.
/// </summary>
internal sealed class NonInteractiveException : Exception
{
    public NonInteractiveException(string? symbolDisplayName)
        : base(symbolDisplayName is null
            ? InteractionServiceStrings.SelectionPromptUnavailable
            : $"Required input {symbolDisplayName} was not provided in non-interactive mode.")
    {
        SymbolDisplayName = symbolDisplayName;
    }

    public string? SymbolDisplayName { get; }
}
