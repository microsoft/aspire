// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.Dcp;
using Aspire.Hosting.Dcp.Model;
using V2EnvVar = Aspire.Hosting.Dcp.Model.V2.EnvVar;

namespace Aspire.Hosting.Tests.Dcp;

[Trait("Partition", "4")]
public class DcpSnapshotUtilitiesTests
{
    [Fact]
    public void EnvironmentSnapshotsMatchAcrossDcpVersions()
    {
        var v1 = DcpSnapshotUtilities.GetEnvironmentVariables(
            new List<EnvVar>
            {
                new() { Name = "B", Value = "2" },
                new() { Name = null, Value = "ignored" },
                new() { Name = "A", Value = null }
            },
            new List<EnvVar> { new() { Name = "A", Value = "requested" } });
        var v2 = DcpSnapshotUtilities.GetEnvironmentVariables(
            new List<V2EnvVar>
            {
                new() { Name = "B", Value = "2" },
                new() { Name = "A", Value = "" }
            },
            new List<V2EnvVar> { new() { Name = "A", Value = "requested" } });

        Assert.Equal(
            [new EnvironmentVariableSnapshot("A", "", IsFromSpec: true), new EnvironmentVariableSnapshot("B", "2", IsFromSpec: false)],
            v1.ToArray());
        Assert.Equal(v1.ToArray(), v2.ToArray());
    }

    [Fact]
    public void EnvironmentWithoutRequestedSpecIsReportedAsRequested()
    {
        var v1 = DcpSnapshotUtilities.GetEnvironmentVariables(
            new List<EnvVar> { new() { Name = "PATH", Value = "/bin" } },
            (List<EnvVar>?)null);
        var v2 = DcpSnapshotUtilities.GetEnvironmentVariables(
            new List<V2EnvVar> { new() { Name = "PATH", Value = "/bin" } },
            (List<V2EnvVar>?)null);

        Assert.Equal([new EnvironmentVariableSnapshot("PATH", "/bin", IsFromSpec: true)], v1.ToArray());
        Assert.Equal(v1.ToArray(), v2.ToArray());
    }
}
