// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Certificates;

namespace Aspire.Cli.Tests.TestServices;

internal sealed class TestCertificateService : ICertificateService
{
    public Func<CancellationToken, Task<EnsureCertificatesTrustedResult>>? EnsureCertificatesTrustedAsyncCallback { get; set; }

    public TaskCompletionSource? EnsureCertificatesTrustedCalled { get; set; }

    public Task<EnsureCertificatesTrustedResult> EnsureCertificatesTrustedAsync(CancellationToken cancellationToken)
    {
        EnsureCertificatesTrustedCalled?.TrySetResult();

        if (EnsureCertificatesTrustedAsyncCallback is { } callback)
        {
            return callback(cancellationToken);
        }

        return Task.FromResult(new EnsureCertificatesTrustedResult
        {
            EnvironmentVariables = new Dictionary<string, string>(),
            Success = true
        });
    }

    public string? ExportDevCertificatePem(CancellationToken cancellationToken) => null;
}
