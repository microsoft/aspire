// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.Dotnet.WatchEvaluation;

// Aspire starts this program with the dotnet executable of the .NET SDK that `dotnet build` selects for the projects it
// evaluates, on that SDK's runtime and MSBuild (see DotnetWatchProjectEvaluationProtocol):
//   <dotnet> exec --runtimeconfig <sdk>/MSBuild.runtimeconfig.json --depsfile <sdk>/MSBuild.deps.json Aspire.Hosting.Dotnet.WatchEvaluation.dll
// It reads one request from standard input, writes one response line to standard output, and exits with 0 whenever it
// wrote a response.

using var standardOutput = Console.OpenStandardOutput();

// MSBuild, SDK resolvers, and the .NET CLI processes that evaluate file-based apps can write to the console. Only the
// response belongs on standard output, and nothing else that the evaluation writes is passed on, because it can contain
// property values.
Console.SetOut(TextWriter.Null);
Console.SetError(TextWriter.Null);

using (var standardInput = Console.OpenStandardInput())
{
    EvaluationAdapter.WriteOutput(standardOutput, EvaluationAdapter.Run(standardInput));
}

return 0;
