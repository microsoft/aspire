// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Backchannel;
using Spectre.Console;

namespace Aspire.Cli.Interaction;

internal static class InputPromptHelper
{
    public static bool TryParseInputType(string value, out InputType inputType)
    {
        // Publishing uses "secret-text" while resource snapshots use "SecretText". Require
        // one named value rather than accepting Enum.TryParse's numeric or combined values.
        var normalizedType = value.Replace("-", "", StringComparison.Ordinal);
        return Enum.TryParse(normalizedType, ignoreCase: true, out inputType) &&
            string.Equals(Enum.GetName(inputType), normalizedType, StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<string> PromptAsync(
        IInteractionService interactionService,
        InputType inputType,
        string promptText,
        string? value,
        bool required,
        Func<string, ValidationResult>? validator,
        CancellationToken cancellationToken)
    {
        if (inputType == InputType.Boolean)
        {
            var confirmed = await interactionService.PromptConfirmAsync(
                promptText,
                PromptBinding.CreateDefault(bool.TryParse(value, out var defaultValue) && defaultValue),
                cancellationToken).ConfigureAwait(false);

            return confirmed.ToString().ToLowerInvariant();
        }

        if (inputType is not (InputType.Text or InputType.SecretText or InputType.Number))
        {
            throw new InvalidOperationException($"Unsupported input type: {inputType}");
        }

        return await interactionService.PromptForStringAsync(
            promptText,
            validator,
            isSecret: inputType == InputType.SecretText,
            required: required,
            binding: PromptBinding.CreateDefault(value),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
