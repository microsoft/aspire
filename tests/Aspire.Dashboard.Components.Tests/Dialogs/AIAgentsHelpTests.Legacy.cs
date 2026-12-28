// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Legacy.Dialogs;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Dialogs;

public partial class AIAgentsHelpTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyHelp_ShowsRunnableCommandWithSpanishUICulture(bool isAppHost)
    {
        AssertSpanishHelp<LegacyAIAgentsDialog>(isAppHost);
    }
}
