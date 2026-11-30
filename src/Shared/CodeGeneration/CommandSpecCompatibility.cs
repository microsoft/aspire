// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Reflection;
using Aspire.TypeSystem;

namespace Aspire.Shared.CodeGeneration;

/// <summary>
/// Sets members of <see cref="CommandSpec"/> that may be missing from an older Aspire.TypeSystem.
/// Used by the polyglot language supports.
/// </summary>
internal static class CommandSpecCompatibility
{
    private static readonly PropertyInfo? s_displayNameProperty =
        typeof(CommandSpec).GetProperty(nameof(CommandSpec.DisplayName), BindingFlags.Instance | BindingFlags.Public);

    /// <summary>
    /// Sets <see cref="CommandSpec.DisplayName"/> when the loaded contract has it, and returns the command.
    /// </summary>
    public static CommandSpec WithDisplayName(this CommandSpec commandSpec, string displayName)
    {
        // The CLI force-shares Aspire.TypeSystem with language supports across SDK version skew. Setting
        // the property directly would throw MissingMethodException with an older CLI bundle, so probe
        // for it and let an older CLI fall back to describing the command by its command line.
        // https://github.com/microsoft/aspire/issues/19503
        s_displayNameProperty?.SetValue(commandSpec, displayName);
        return commandSpec;
    }
}
