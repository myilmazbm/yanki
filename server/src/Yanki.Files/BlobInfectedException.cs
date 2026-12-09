using Yanki.Core.Files;

namespace Yanki.Files;

/// <summary>
/// The file system refused an object as infected (m4-files-av, plan entry "m4-lab-node-files birleşti" (d) 1): the
/// server's own real-time protection (Microsoft Defender or another file system filter) detected the content and failed
/// the call with Windows' error for it. Not an outage and not a busy object: the content is harmful, and every caller ends
/// the file harmful through <see cref="Scanning.FileContentLoss"/>. Raised by <see cref="ShareBlobStore"/> for
/// <see cref="ErrorVirusInfected"/> and <see cref="ErrorVirusDeleted"/>.
/// </summary>
/// <remarks>
/// The codes are Windows' system error codes (learn.microsoft.com/windows/win32/debug/system-error-codes--0-499-):
/// ERROR_VIRUS_INFECTED, 225 (0xE1), "Operation did not complete successfully because the file contains a virus or
/// potentially unwanted software", and ERROR_VIRUS_DELETED, 226 (0xE2), "This file contains a virus or potentially unwanted
/// software and cannot be opened. Due to the nature of this virus or potentially unwanted software, the file has been
/// removed from this location". Over SMB the server's NTSTATUS (STATUS_VIRUS_INFECTED, STATUS_VIRUS_DELETED) reaches the
/// client as the same two codes.
/// </remarks>
public sealed class BlobInfectedException : BlobStoreException
{
    /// <summary>ERROR_VIRUS_INFECTED.</summary>
    public const int ErrorVirusInfected = 225;

    /// <summary>ERROR_VIRUS_DELETED.</summary>
    public const int ErrorVirusDeleted = 226;

    public BlobInfectedException()
    {
    }

    public BlobInfectedException(string message)
        : base(message)
    {
    }

    public BlobInfectedException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception for Windows' code <paramref name="windowsError"/> (225 or 226).</summary>
    public BlobInfectedException(string message, Exception? innerException, int windowsError)
        : base(message, innerException)
    {
        WindowsError = windowsError;
    }

    /// <summary>
    /// Windows' code the file system answered with: <see cref="ErrorVirusInfected"/> (225) or <see cref="ErrorVirusDeleted"/>
    /// (226); 0 when it was not given (event 4320 names it, M4 m4-lab2-findings).
    /// </summary>
    public int WindowsError { get; }

    /// <summary>
    /// Windows' code behind <paramref name="ex"/>: the store's translation (<see cref="WindowsError"/>) or a raw stream's
    /// error that carries 225 or 226 (<see cref="IsInfected"/>); 0 otherwise.
    /// </summary>
    public static int ErrorOf(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        if (ex is BlobInfectedException infected)
        {
            return infected.WindowsError;
        }

        int code = (ex.HResult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000) ? ex.HResult & 0xFFFF : ex.HResult;
        return IsInfectedCode(code) ? code : 0;
    }

    /// <summary>True when <paramref name="win32Code"/> is one of the two codes.</summary>
    public static bool IsInfectedCode(int win32Code) => win32Code is ErrorVirusInfected or ErrorVirusDeleted;

    /// <summary>
    /// True when <paramref name="ex"/> carries one of the two codes (its <see cref="Exception.HResult"/> as a Win32 code or
    /// as HRESULT_FROM_WIN32): a raw stream's read that the file system refused after the open, which no store call
    /// translated.
    /// </summary>
    public static bool IsInfected(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        int code = (ex.HResult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000) ? ex.HResult & 0xFFFF : ex.HResult;
        return IsInfectedCode(code);
    }
}
