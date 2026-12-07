#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Prints the same-repository issue numbers a source PR closes (Fixes/Closes/Resolves #N), one per line.
// Used by .github/workflows/pr-docs-check.md; run without arguments for usage.

#:property PublishAot=false
#:include Lib/Cli.cs
#:include Lib/Json.cs
#:include Lib/PrContext.cs

return Aspire.PrDocsCheck.Cli.CreateDefault().RunLinkedIssues(args);
