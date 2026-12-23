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

var command = new RootCommand("Prints the same-repository issue numbers a source PR closes (Fixes/Closes/Resolves #N), one per line.")
{
    prArgument,
};

command.SetAction(parseResult =>
{
    var pr = Json.ParseFile(parseResult.GetRequiredValue(prArgument));
    foreach (var number in PrContext.ExtractLinkedIssueNumbers(pr.GetString("body")))
    {
        Text.WriteLine(Console.Out, number);
    }
});

// Response files (@path) are disabled: arguments are file paths and values from the workflow.
return command.Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null }).Invoke();
