#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Resolves who owns the docs PR (assignees, SME reviewer) and renders the People footer.
// Used by .github/workflows/pr-docs-check.md; run without arguments for usage.

#:property PublishAot=false
#:include Lib/Cli.cs
#:include Lib/Json.cs
#:include Lib/People.cs

return Aspire.PrDocsCheck.Cli.CreateDefault().RunPeople(args);
