// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Bundles;

namespace Aspire.Cli.Tests.TestServices;

/// <summary>
/// A test payload provider that returns a fresh stream on each call to <see cref="OpenPayload"/>,
/// either a <see cref="MemoryStream"/> over a pre-built <c>byte[]</c> or one created by a factory.
/// </summary>
internal sealed class TestBundlePayloadProvider : IBundlePayloadProvider
{
    private readonly Func<Stream>? _openPayload;

    public TestBundlePayloadProvider(byte[] payload)
    {
        if (payload.Length > 0)
        {
            _openPayload = () => new MemoryStream(payload);
        }
    }

    public TestBundlePayloadProvider(Func<Stream> openPayload)
    {
        _openPayload = openPayload;
    }

    public bool HasPayload => _openPayload is not null;

    public Stream? OpenPayload() => _openPayload?.Invoke();
}
