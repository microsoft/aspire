#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Resolves and cross-checks the aspire.dev base branch for the create_pull_request safe output.
// Used by .github/workflows/pr-docs-check.md; run without arguments for usage.

#:property PublishAot=false
#:include Lib/Cli.cs
#:include Lib/Json.cs
#:include Lib/SafeOutputTarget.cs

return Aspire.PrDocsCheck.Cli.CreateDefault().RunResolveSafeOutputTarget(args);
