// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.ComponentModel;

namespace Aspire.Cli.Bundles;

/// <summary>
/// The bundle extraction step that failed.
/// </summary>
internal enum BundleExtractionPhase
{
    /// <summary>Checking the existing layout or creating the extraction directories.</summary>
    Prepare,

    /// <summary>Unpacking the embedded payload into a temporary directory.</summary>
    Unpack,

    /// <summary>Checking that the unpacked bundle contains its required files.</summary>
    Verify,

    /// <summary>Moving the unpacked bundle to its versioned directory.</summary>
    Promote,

    /// <summary>Pointing the public <c>bundle</c> link at the versioned directory.</summary>
    ActivateLink,

    /// <summary>Discovering the layout through the activated link.</summary>
    ValidateLayout,
}

/// <summary>
/// The underlying cause of a bundle extraction failure, classified from the inner exception.
/// </summary>
internal enum BundleExtractionFailureReason
{
    /// <summary>The cause could not be classified.</summary>
    Unknown,

    /// <summary>The file system denied access.</summary>
    AccessDenied,

    /// <summary>A file or directory was in use by another process.</summary>
    FileInUse,

    /// <summary>The disk is full.</summary>
    DiskFull,

    /// <summary>The embedded payload could not be read as a valid archive.</summary>
    CorruptPayload,
}

/// <summary>
/// Thrown when the embedded bundle cannot be extracted.
/// </summary>
/// <remarks>
/// The message is chosen only from <see cref="Phase"/> and <see cref="Reason"/> and never includes
/// paths or the inner exception's text. Telemetry records the exception message, so it must stay a
/// small, fixed set of values. The inner exception keeps the full detail for the local CLI log.
/// The message is also the advice shown to the user because many commands display
/// <see cref="Exception.Message"/> directly.
/// </remarks>
internal sealed class BundleExtractionException : InvalidOperationException
{
    // Win32 error codes. Windows IOExceptions carry them as an HRESULT of 0x8007xxxx, and
    // Win32Exception (thrown when creating a junction) carries them as NativeErrorCode.
    // See https://learn.microsoft.com/windows/win32/debug/system-error-codes--0-499-
    private const int AccessDeniedWin32Error = 5;
    private const int SharingViolationWin32Error = 32;
    private const int LockViolationWin32Error = 33;
    private const int HandleDiskFullWin32Error = 39;
    private const int DiskFullWin32Error = 112;

    private const int AccessDeniedHResult = unchecked((int)0x80070000) | AccessDeniedWin32Error;
    private const int SharingViolationHResult = unchecked((int)0x80070000) | SharingViolationWin32Error;
    private const int LockViolationHResult = unchecked((int)0x80070000) | LockViolationWin32Error;
    private const int HandleDiskFullHResult = unchecked((int)0x80070000) | HandleDiskFullWin32Error;
    private const int DiskFullHResult = unchecked((int)0x80070000) | DiskFullWin32Error;

    // On Unix, .NET reports errno values without a dedicated exception type as an IOException whose
    // HResult is the raw errno. ENOSPC is 28 on both Linux and macOS.
    // See https://github.com/dotnet/runtime/blob/main/src/libraries/Common/src/Interop/Unix/Interop.IOErrors.cs
    private const int UnixNoSpaceErrno = 28;

    public BundleExtractionException(BundleExtractionPhase phase, Exception? innerException = null)
        : this(phase, ClassifyReason(innerException), innerException)
    {
    }

    private BundleExtractionException(BundleExtractionPhase phase, BundleExtractionFailureReason reason, Exception? innerException)
        : base(CreateMessage(phase, reason), innerException)
    {
        Phase = phase;
        Reason = reason;
    }

    /// <summary>
    /// Gets the extraction step that failed.
    /// </summary>
    public BundleExtractionPhase Phase { get; }

    /// <summary>
    /// Gets the classified cause of the failure.
    /// </summary>
    public BundleExtractionFailureReason Reason { get; }

    internal static BundleExtractionFailureReason ClassifyReason(Exception? exception)
    {
        return exception switch
        {
            // EndOfStreamException derives from IOException, so match it before the HResult checks.
            InvalidDataException or EndOfStreamException => BundleExtractionFailureReason.CorruptPayload,
            UnauthorizedAccessException or IOException { HResult: AccessDeniedHResult } => BundleExtractionFailureReason.AccessDenied,
            IOException { HResult: SharingViolationHResult or LockViolationHResult } => BundleExtractionFailureReason.FileInUse,
            IOException { HResult: DiskFullHResult or HandleDiskFullHResult or UnixNoSpaceErrno } => BundleExtractionFailureReason.DiskFull,
            Win32Exception { NativeErrorCode: AccessDeniedWin32Error } => BundleExtractionFailureReason.AccessDenied,
            Win32Exception { NativeErrorCode: SharingViolationWin32Error or LockViolationWin32Error } => BundleExtractionFailureReason.FileInUse,
            Win32Exception { NativeErrorCode: DiskFullWin32Error or HandleDiskFullWin32Error } => BundleExtractionFailureReason.DiskFull,
            _ => BundleExtractionFailureReason.Unknown,
        };
    }

    private static string CreateMessage(BundleExtractionPhase phase, BundleExtractionFailureReason reason)
    {
        var failure = phase switch
        {
            BundleExtractionPhase.Prepare => "The Aspire CLI could not prepare its bundle directory.",
            BundleExtractionPhase.Unpack => "The Aspire CLI could not unpack its embedded bundle.",
            BundleExtractionPhase.Verify => "The unpacked Aspire CLI bundle is missing required files.",
            BundleExtractionPhase.Promote => "The Aspire CLI could not move its unpacked bundle into place.",
            BundleExtractionPhase.ActivateLink => "The Aspire CLI could not activate its unpacked bundle.",
            BundleExtractionPhase.ValidateLayout => "The Aspire CLI could not find its bundle after activating it.",
            _ => throw new ArgumentOutOfRangeException(nameof(phase), phase, null),
        };

        // Retrying the original command preserves the extraction directory. A bare
        // 'aspire setup --force' defaults to its parent for managed installs such as WinGet.
        const string retryAdvice = "Retry the same command. If it still fails, reinstall the Aspire CLI using your original installer or package manager (such as WinGet).";
        var advice = (phase, reason) switch
        {
            (_, BundleExtractionFailureReason.AccessDenied) =>
                $"Access was denied. Check that you can write to the Aspire installation directory and that antivirus software is not blocking it. {retryAdvice}",
            (_, BundleExtractionFailureReason.FileInUse) =>
                $"A file is in use by another process. Close other Aspire processes. {retryAdvice}",
            (_, BundleExtractionFailureReason.DiskFull) =>
                $"The disk is full. Free up disk space. {retryAdvice}",
            (_, BundleExtractionFailureReason.CorruptPayload) =>
                "The embedded bundle is corrupt. Reinstall the Aspire CLI.",
            (BundleExtractionPhase.Verify, _) =>
                $"Antivirus software might have removed files. {retryAdvice}",
            (BundleExtractionPhase.ValidateLayout, _) =>
                "Reinstall the Aspire CLI. If the problem continues, report it at https://github.com/microsoft/aspire/issues and include the CLI log.",
            _ => retryAdvice,
        };

        return $"{failure} {advice}";
    }
}
