// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

extern alias RemoteHost;

using Aspire.Hosting.RemoteHost.Ats;
using Aspire.Hosting.RemoteHost.Diagnostics;
using Aspire.Hosting.RemoteHost.Language;
using Aspire.Shared.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
// Aspire.Hosting and Aspire.Hosting.RemoteHost both compile the shared process primitives as internal
// types visible to this project; the aliases select RemoteHost's copies.
using ChildProcessFactory = RemoteHost::Aspire.Shared.ChildProcessFactory;

namespace Aspire.Hosting.RemoteHost.Tests;

public static class IntegrationHostTestServices
{
    internal static IntegrationHostLauncher CreateLauncher(
        LanguageSupportResolver resolver, ExternalCapabilityRegistry registry, IConfiguration configuration,
        IHostApplicationLifetime lifetime, ILogger<IntegrationHostLauncher> logger)
    {
        var settings = new IntegrationHostConfiguration(configuration);
        var telemetry = RemoteHostProfilingTelemetry.Disabled;
        var temporaryStorage = TestTemporaryStorage.Create();

        return new IntegrationHostLauncher(
            new IntegrationHostProcessLauncher(resolver, settings, telemetry, logger, new ChildProcessFactory(NullLogger<ChildProcessFactory>.Instance, temporaryStorage), temporaryStorage, TimeProvider.System),
            registry, settings, lifetime, logger, telemetry, TimeProvider.System);
    }
}
