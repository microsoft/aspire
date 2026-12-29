// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Cli.Resources;
using Aspire.Cli.Utils;

namespace Aspire.Cli.Interaction;

/// <summary>
/// Thrown when a required value cannot be resolved without interactive input.
/// Caught centrally by BaseCommand to return a standard exit code.
/// </summary>
internal sealed class NonInteractiveException : Exception
{
    private NonInteractiveException(string message)
        : base(message)
    {
    }

    public static NonInteractiveException ForRequiredInput(string symbolDisplayName) =>
        new(string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.NonInteractiveRequiredInputNotProvided, symbolDisplayName));

    public static NonInteractiveException ForUnavailableSelectionPrompt(string promptText) =>
        new(string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.SelectionPromptUnavailableForChoice, StringUtils.RemoveMarkup(promptText).Trim()));

    public static NonInteractiveException ForUnavailableSelectionPrompt(string promptText, string commandLineExample) =>
        new(string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.SelectionPromptUnavailableWithAlternative, StringUtils.RemoveMarkup(promptText).Trim(), commandLineExample));

    public static NonInteractiveException ForUnavailableConfirmationPrompt(string promptText) =>
        new(string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.ConfirmationPromptUnavailable, StringUtils.RemoveMarkup(promptText).Trim()));

    public static NonInteractiveException ForUnavailableTextPrompt(string promptText) =>
        new(string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.TextPromptUnavailable, StringUtils.RemoveMarkup(promptText).Trim()));

    public static NonInteractiveException ForPromptInNonInteractiveMode(string promptText) =>
        new(string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.PromptUnavailableInNonInteractiveMode, StringUtils.RemoveMarkup(promptText).Trim()));
}
