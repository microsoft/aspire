#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Validates the documentation outcome and decides which trusted side effects may run.
// Used by .github/workflows/pr-docs-check.md; run without arguments for usage.

#:property PublishAot=false
#:include Lib/Cli.cs
#:include Lib/Json.cs
#:include Lib/SafeOutputTarget.cs
#:include Lib/OutcomeValidator.cs

return Aspire.PrDocsCheck.Cli.CreateDefault().RunValidateOutcome(args);
