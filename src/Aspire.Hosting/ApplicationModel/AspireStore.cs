// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO.Hashing;
using Aspire.Hosting.Utils;

namespace Aspire.Hosting.ApplicationModel;

internal sealed class AspireStore : IAspireStore
{
    internal const string AspireStorePathKeyName = "Aspire:Store:Path";

    private readonly string _basePath;
    private readonly IFileSystemService _directoryService;

    /// <summary>
    /// Initializes a new instance of the <see cref="AspireStore"/> class with the specified base path.
    /// </summary>
    /// <param name="basePath">The base path for the store.</param>
    /// <param name="directoryService">The directory service for creating temp directories.</param>
    /// <returns>A new instance of <see cref="AspireStore"/>.</returns>
    public AspireStore(string basePath, IFileSystemService directoryService)
    {
        ArgumentNullException.ThrowIfNull(basePath);
        ArgumentNullException.ThrowIfNull(directoryService);

        if (!Path.IsPathRooted(basePath))
        {
            throw new ArgumentException($"An absolute path is required: '${basePath}'", nameof(basePath));
        }

        _basePath = basePath;
        _directoryService = directoryService;
        EnsureDirectory();
    }

    public string BasePath => _basePath;

    public string GetFileNameWithContent(string filenameTemplate, Stream contentStream)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filenameTemplate);
        ArgumentNullException.ThrowIfNull(contentStream);

        EnsureDirectory();

        // Strip any folder information from the filename.
        filenameTemplate = Path.GetFileName(filenameTemplate);

        // Create a temporary file to write the content to.
        var tempFileName = _directoryService.TempDirectory.CreateTempFile().Path;

        // Fast, non-cryptographic hash.
        var hash = new XxHash3();

        // Write the content to the temporary file while also building a hash.
        using (var fileStream = File.OpenWrite(tempFileName))
        {
            using var digestStream = new HashDigestStream(fileStream, hash);
            contentStream.CopyTo(digestStream);
        }

        var name = Path.GetFileNameWithoutExtension(filenameTemplate);
        var ext = Path.GetExtension(filenameTemplate);
        var finalFilePath = Path.Combine(_basePath, $"{name}.{Convert.ToHexString(hash.GetCurrentHash())[..12].ToLowerInvariant()}{ext}");

        if (!File.Exists(finalFilePath))
        {
            CopyToStore(tempFileName, finalFilePath);
        }

        try
        {
            File.Delete(tempFileName);
        }
        catch
        {
        }

        return finalFilePath;
    }

    private static void CopyToStore(string sourcePath, string finalFilePath)
    {
        // Several AppHosts can share a store, for example two test projects that start the same AppHost. Copying
        // straight to the final path would let one of them see a file that another is still writing. Copy to a
        // unique name first and then rename it. The copy has to be in the store, not the temp directory, because
        // a rename is only atomic within a volume.
        // The random name has 12 characters and the final name has at least 13 (a dot and a 12 character hash), so
        // the staging path fits whenever the final path does, even for a store path close to the OS limit.
        var stagingPath = Path.Combine(Path.GetDirectoryName(finalFilePath)!, Path.GetRandomFileName());

        try
        {
            File.Copy(sourcePath, stagingPath);
            File.Move(stagingPath, finalFilePath);
        }
        catch (IOException) when (File.Exists(finalFilePath))
        {
            // Another AppHost created the file first. The name contains a hash of the content, so its file is
            // equivalent, and replacing it could fail on Windows if that AppHost already has it open.
        }
        finally
        {
            try
            {
                // Does nothing when the file was moved.
                File.Delete(stagingPath);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// Ensures that the directory for the store exists.
    /// </summary>
    private void EnsureDirectory()
    {
        if (!string.IsNullOrEmpty(_basePath))
        {
            Directory.CreateDirectory(_basePath);
        }
    }
}
