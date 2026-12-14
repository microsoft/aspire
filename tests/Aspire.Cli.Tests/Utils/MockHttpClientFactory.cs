// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Cli.Tests.Utils;

/// <summary>
/// Mock HTTP client factory that creates clients using the specified handler.
/// Useful for testing code that depends on IHttpClientFactory.
/// </summary>
internal sealed class MockHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public TimeSpan? Timeout { get; init; }

    /// <summary>
    /// Creates an HTTP client using the configured handler.
    /// </summary>
    /// <param name="name">The name of the client (ignored).</param>
    /// <returns>An HTTP client configured with the mock handler.</returns>
    public HttpClient CreateClient(string name)
    {
        var client = new HttpClient(handler, disposeHandler: false);
        if (Timeout is { } timeout)
        {
            client.Timeout = timeout;
        }

        return client;
    }
}
