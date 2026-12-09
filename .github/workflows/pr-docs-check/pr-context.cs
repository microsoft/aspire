#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Used by .github/workflows/pr-docs-check.md; run with --help for usage.
#:package System.CommandLine
#:include Lib/Json.cs
#:include Lib/PrContext.cs

using System.CommandLine;
using Aspire.PrDocsCheck;

var prArgument = new Argument<string>("pr.json") { Description = "Body of GET /repos/microsoft/aspire/pulls/{N}." };
var filesArgument = new Argument<string>("files.json") { Description = "Paginated, JSON-arrayed body of GET .../pulls/{N}/files." };
var outArgument = new Argument<string>("out.json") { Description = "Where to write the compact PR context." };

var command = new RootCommand("Writes .pr-docs-check/pr.json, the compact source PR projection the agent reads in Step 1.")
{
    prArgument,
    filesArgument,
    outArgument,
};

command.SetAction(parseResult =>
{
    var context = PrContext.BuildContext(
        Json.ParseFile(parseResult.GetRequiredValue(prArgument)),
        Json.ParseFile(parseResult.GetRequiredValue(filesArgument)).Items());
    Json.WriteFile(parseResult.GetRequiredValue(outArgument), context);
});

// Response files (@path) are disabled: arguments are file paths and values from the workflow.
return command.Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null }).Invoke();
