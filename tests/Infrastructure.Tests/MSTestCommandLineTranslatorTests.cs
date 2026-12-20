// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Tests.MSTest;
using Xunit;

namespace Infrastructure.Tests;

public sealed class MSTestCommandLineTranslatorTests
{
    [Fact]
    public void CiExclusionsBecomeASingleCategoryFilterAndOtherArgumentsPassThrough()
    {
        var result = MSTestCommandLineTranslator.Translate([
            "--report-trx",
            "--filter-not-trait", "category=failing",
            "--filter-not-trait", "quarantined=true",
            "--filter-not-trait", "outerloop=true",
            "--ignore-exit-code", "8"]);

        Assert.Equal(
            ["--report-trx", "--ignore-exit-code", "8", "--filter", "TestCategory!=failing&TestCategory!=quarantined&TestCategory!=outerloop"],
            result);
    }

    [Fact]
    public void IncludesOfOneKindAreOredAndDifferentKindsAreAnded()
    {
        var result = MSTestCommandLineTranslator.Translate([
            "--filter-class", "Aspire.Foo.BarTests", "*.BazTests",
            "--filter-method", "*.Run",
            "--filter-namespace", "Aspire.Foo",
            "--filter-trait", "quarantined=true"]);

        Assert.Equal(
            ["--filter", "(ClassName=Aspire.Foo.BarTests|ClassName~.BazTests)&(FullyQualifiedName~.Run)&(FullyQualifiedName~Aspire.Foo.)&(TestCategory=quarantined)"],
            result);
    }

    [Fact]
    public void ExistingFilterIsKeptAndInlineValuesAndOperatorCharactersAreHandled()
    {
        var result = MSTestCommandLineTranslator.Translate([
            "--filter", "Priority=1|Priority=2",
            "--filter-not-trait=owner=a&b",
            "--filter-method:Aspire.Foo.BarTests.Run"]);

        Assert.Equal(
            ["--filter", @"(Priority=1|Priority=2)&(FullyQualifiedName=Aspire.Foo.BarTests.Run)&TestCategory!=owner:a\&b"],
            result);
    }

    [Fact]
    public void ArgumentsWithoutFiltersAreUnchanged()
    {
        string[] args = ["--list-tests", "--results-directory", "out", "--filter-uid", "abc"];

        Assert.Equal(args, MSTestCommandLineTranslator.Translate(args));
    }
}
