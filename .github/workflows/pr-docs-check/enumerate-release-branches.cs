#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Prints the release/* branches that exist on microsoft/aspire.dev.
// Used by .github/workflows/pr-docs-check.md; run without arguments for usage.

#:property PublishAot=false
#:include Lib/Cli.cs
#:include Lib/Json.cs
#:include Lib/Processes.cs
#:include Lib/ReleaseBranches.cs

return Aspire.PrDocsCheck.Cli.CreateDefault().RunEnumerateReleaseBranches(args);
