namespace Yanki.Files.Scanning;

/// <summary>
/// How an AMSI answer is read, by the documented rule rather than by comparing with one value
/// (learn.microsoft.com/windows/win32/api/amsi/nf-amsi-amsiscanbuffer: "If this function succeeds, it returns S_OK";
/// .../ne-amsi-amsi_result: 0 CLEAN "known good", 1 NOT_DETECTED, 1..32767 "an estimated risk level", the
/// BLOCKED_BY_ADMIN range "blocked by the admin specified policy", "any return result equal to or larger than 32768 is
/// considered malware"; .../nf-amsi-amsiresultismalware). The numeric bounds of the admin range (0x4000..0x4FFF) are
/// amsi.h's, not the page's.
/// </summary>
public static class AmsiResults
{
    /// <summary>AMSI_RESULT_CLEAN.</summary>
    public const int Clean = 0;

    /// <summary>AMSI_RESULT_NOT_DETECTED.</summary>
    public const int NotDetected = 1;

    /// <summary>AMSI_RESULT_BLOCKED_BY_ADMIN_START (amsi.h).</summary>
    public const int BlockedByAdminStart = 0x4000;

    /// <summary>AMSI_RESULT_BLOCKED_BY_ADMIN_END (amsi.h).</summary>
    public const int BlockedByAdminEnd = 0x4FFF;

    /// <summary>AMSI_RESULT_DETECTED: this and every larger value is malware (AmsiResultIsMalware).</summary>
    public const int Detected = 32768;

    /// <summary>
    /// Reads one answer. An HRESULT other than S_OK is an error whatever <paramref name="result"/> holds; malware is
    /// "at or above AMSI_RESULT_DETECTED" (the result is unsigned in amsi.h, so a negative value is read as above it);
    /// only CLEAN and NOT_DETECTED are "no detection"; a risk level in between is not something this job may call clean.
    /// </summary>
    public static ScanVerdict Interpret(int hresult, int result)
    {
        if (hresult != 0)
        {
            return ScanVerdict.Error;
        }

        uint value = unchecked((uint)result);
        if (value >= Detected)
        {
            return ScanVerdict.Malware;
        }

        if (value is >= BlockedByAdminStart and <= BlockedByAdminEnd)
        {
            return ScanVerdict.BlockedByAdmin;
        }

        return value is Clean or NotDetected ? ScanVerdict.NoDetection : ScanVerdict.RiskReported;
    }
}
