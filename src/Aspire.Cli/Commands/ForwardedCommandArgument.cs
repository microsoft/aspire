// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;

namespace Aspire.Cli.Commands;

/// <summary>
/// A command argument that holds another program's command line, such as the command in
/// <c>aspire otel record -- dotnet test</c>.
/// </summary>
/// <remarks>
/// <see cref="ParseResultHelper.GetLoggableArguments"/> logs ordinary command arguments verbatim because the CLI
/// consumes them. This one is forwarded to another program, so its values can carry that program's secrets (tokens
/// substituted into the command line, for example) and are redacted like AppHost arguments instead. The
/// <c>--</c> separator can't be relied on to mark the boundary: System.CommandLine also binds the values when it
/// is omitted, as in <c>aspire otel record printf secret</c>.
/// </remarks>
internal sealed class ForwardedCommandArgument(string name) : Argument<string[]>(name);
