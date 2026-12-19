// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;

namespace CiHealth;

internal static class PriorSeed
{
    public static async Task<JsonObject?> ReadAsync(string head, Func<CancellationToken, Task<byte[]>> download,
        string repository, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (head.Length == 0)
        {
            Console.Error.WriteLine("Full CI seed bootstrap: the destination branch is absent.");
            return null;
        }
        for (var attempt = 0; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                var data = await download(timeout.Token).ConfigureAwait(false);
                using var stream = new MemoryStream(data);
                return SeedCodec.Read(stream, repository, now);
            }
            catch (Exception error) when (attempt == 0 && !cancellationToken.IsCancellationRequested &&
                (error is HttpRequestException or IOException or OperationCanceledException))
            {
                // Validation errors (InvalidDataException) are not transport
                // failures; they never authorize retry or history replacement.
                Console.Error.WriteLine($"Retrying CI seed read once after {error.GetType().Name}.");
            }
        }
    }

    public static async Task<byte[]> DownloadAsync(HttpClient client, string repository, string head, CancellationToken cancellationToken)
    {
        if (!SeedStore.IsHead(head) || repository.Split('/') is not [var owner, var name] ||
            string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidDataException("Invalid pinned seed location.");
        }
        var uri = new Uri($"https://raw.githubusercontent.com/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/{head}/{SeedStore.FileName}");
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var length = response.Content.Headers.ContentLength;
        if (length > SeedCodec.MaxCompressedBytes)
        {
            throw new InvalidDataException("Seed exceeds the compressed transfer limit.");
        }
        using var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var result = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (result.Length + count > SeedCodec.MaxCompressedBytes)
            {
                throw new InvalidDataException("Seed exceeds the compressed transfer limit.");
            }
            result.Write(buffer, 0, count);
        }
        if (length is not null && result.Length != length)
        {
            throw new EndOfStreamException("Incomplete CI seed response.");
        }
        return result.ToArray();
    }
}
