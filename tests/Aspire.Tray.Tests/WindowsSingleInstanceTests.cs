// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.Versioning;
using System.Security.Principal;

namespace Aspire.Tray.Tests;

[TestClass]
public class WindowsSingleInstanceTests
{
    public static bool SupportsWindows => OperatingSystem.IsWindows();

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(WindowsSingleInstanceTests), nameof(SupportsWindows), IgnoreMessage = "The state directory and SID are Windows-specific.")]
    [SupportedOSPlatform("windows")]
    public void StateAndActivationArePerUserAndVersionIndependent()
    {
        using var identity = WindowsIdentity.GetCurrent();
        Assert.AreEqual(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Aspire", "Tray"),
            WindowsSingleInstance.DirectoryPath);
        Assert.AreEqual($"Aspire.Tray.User.{identity.User!.Value}.control-v1", WindowsSingleInstance.ActivationPipeName);
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(WindowsSingleInstanceTests), nameof(SupportsWindows), IgnoreMessage = "The mutex uses Windows current-user ACLs.")]
    [SupportedOSPlatform("windows")]
    public void MutexOwnershipIsExclusiveUntilReleasedOnItsOwningThread()
    {
        var name = $"Aspire.Tray.Tests.{Guid.NewGuid():N}";
        using (var owner = WindowsSingleInstance.TryAcquire(name))
        {
            Assert.IsNotNull(owner);
            Exception? failure = null;
            var contender = new Thread(() =>
            {
                try
                {
                    using var competing = WindowsSingleInstance.TryAcquire(name);
                    Assert.IsNull(competing);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });
            contender.Start();
            Assert.IsTrue(contender.Join(TimeSpan.FromSeconds(10)));
            Assert.IsNull(failure);
        }

        using var nextOwner = WindowsSingleInstance.TryAcquire(name);
        Assert.IsNotNull(nextOwner);
    }
}
