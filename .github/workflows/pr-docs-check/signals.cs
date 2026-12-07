#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Writes .pr-docs-check/signals.json, the deterministic catalog of user-facing change signals.
// Used by .github/workflows/pr-docs-check.md; run without arguments for usage.

#:property PublishAot=false
#:include Lib/Cli.cs
#:include Lib/Json.cs
#:include Lib/Signals.cs

return Aspire.PrDocsCheck.Cli.CreateDefault().RunSignals(args);
