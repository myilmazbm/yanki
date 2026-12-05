using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace Yanki.Files.Scanning;

/// <summary>What Microsoft Defender's own status says about the proof (M4 plan T13, the lead's decision after review F3).</summary>
public enum DefenderActivity
{
    /// <summary>The registered provider is not Microsoft Defender alone: its status is not read; the proof and its age are the safeguard.</summary>
    NotApplicable,

    /// <summary>The antimalware service runs normally (<c>AMRunningMode</c> Normal) with real-time protection on.</summary>
    Active,

    /// <summary>Real-time protection (or antivirus protection) is off: the proof is not valid.</summary>
    RealTimeProtectionOff,

    /// <summary>The antimalware service is not running normally (passive, EDR block mode, disabled): the proof is not valid.</summary>
    NotRunningNormally,

    /// <summary>
    /// The status could not be read (no rights, the namespace or class is absent) or does not say enough. The proof is NOT
    /// invalidated for it: its maximum age stays the safeguard and doctor shows "status unknown".
    /// </summary>
    Unknown,
}

/// <summary>
/// One read of <c>MSFT_MpComputerStatus</c> (namespace <c>root\Microsoft\Windows\Defender</c>): the fields the rule uses,
/// each null when absent, or the reason the read failed.
/// </summary>
/// <param name="AMRunningMode">Documented values: Normal, Passive, EDR Block Mode (others, e.g. "SxS Passive Mode", exist).</param>
/// <param name="AMServiceEnabled">"If the AM Engine is enabled".</param>
/// <param name="AntivirusEnabled">"Whether Antivirus protection is enabled".</param>
/// <param name="RealTimeProtectionEnabled">"Whether real-time protection is enabled".</param>
/// <param name="Failure">Why nothing could be read (an English category and an HRESULT, never a message from the system), or null.</param>
public sealed record DefenderStatusReading(
    string? AMRunningMode,
    bool? AMServiceEnabled,
    bool? AntivirusEnabled,
    bool? RealTimeProtectionEnabled,
    string? Failure = null)
{
    /// <summary>A failed read.</summary>
    public static DefenderStatusReading Unreadable(string failure) => new(null, null, null, null, failure);
}

/// <summary>Defender's status as the proof rule sees it.</summary>
/// <param name="Activity">The classification.</param>
/// <param name="Reading">The read it came from, or null when not applicable.</param>
public sealed record DefenderStatus(DefenderActivity Activity, DefenderStatusReading? Reading)
{
    /// <summary>The status when the provider is not Defender alone.</summary>
    public static DefenderStatus NotApplicable { get; } = new(DefenderActivity.NotApplicable, null);

    /// <summary>The value Defender reports for its normal, active mode.</summary>
    public const string NormalRunningMode = "Normal";

    /// <summary>
    /// Classifies a read. Any field that says "off" wins (fails closed even when another field is missing); "active" needs
    /// all four fields present and good; anything else is unknown. Only the running mode "Normal" counts as normal, so a
    /// value this code does not know is never taken for active.
    /// </summary>
    public static DefenderStatus Classify(DefenderStatusReading reading)
    {
        ArgumentNullException.ThrowIfNull(reading);
        if (reading.Failure is not null)
        {
            return new DefenderStatus(DefenderActivity.Unknown, reading);
        }

        if (reading.AMServiceEnabled == false
            || (reading.AMRunningMode is { Length: > 0 } mode && !string.Equals(mode, NormalRunningMode, StringComparison.OrdinalIgnoreCase)))
        {
            return new DefenderStatus(DefenderActivity.NotRunningNormally, reading);
        }

        if (reading.RealTimeProtectionEnabled == false || reading.AntivirusEnabled == false)
        {
            return new DefenderStatus(DefenderActivity.RealTimeProtectionOff, reading);
        }

        return reading is { AMServiceEnabled: true, AntivirusEnabled: true, RealTimeProtectionEnabled: true, AMRunningMode.Length: > 0 }
            ? new DefenderStatus(DefenderActivity.Active, reading)
            : new DefenderStatus(DefenderActivity.Unknown, reading);
    }

    /// <summary>True when the status makes the proof invalid.</summary>
    public bool InvalidatesProof => Activity is DefenderActivity.RealTimeProtectionOff or DefenderActivity.NotRunningNormally;

    /// <summary>One English line for doctor and logs (field values only; nothing personal).</summary>
    public string Describe() => Activity switch
    {
        DefenderActivity.NotApplicable => "not applicable (the registered provider is not Microsoft Defender alone)",
        DefenderActivity.Active => "active (AMRunningMode Normal, real-time protection on)",
        DefenderActivity.RealTimeProtectionOff => "real-time protection off" + Fields(),
        DefenderActivity.NotRunningNormally => "not running normally" + Fields(),
        _ => Reading?.Failure is { } failure ? "status unknown (" + failure + ")" : "status unknown" + Fields(),
    };

    private string Fields() => Reading is not { } r
        ? string.Empty
        : string.Create(
            CultureInfo.InvariantCulture,
            $" (AMRunningMode {r.AMRunningMode ?? "absent"}, AMServiceEnabled {Show(r.AMServiceEnabled)}, AntivirusEnabled {Show(r.AntivirusEnabled)}, RealTimeProtectionEnabled {Show(r.RealTimeProtectionEnabled)})");

    private static string Show(bool? value) => value is { } v ? (v ? "true" : "false") : "absent";
}

/// <summary>Reads Microsoft Defender's own status, read-only. A seam: tests use a fake and need no Defender.</summary>
public interface IDefenderStatusReader
{
    /// <summary>Reads the status now. Never throws for a failed read: that is <see cref="DefenderStatusReading.Failure"/>.</summary>
    DefenderStatusReading Read();
}

/// <summary>
/// <see cref="IDefenderStatusReader"/> over WMI: the documented management class <c>MSFT_MpComputerStatus</c> in
/// <c>root\Microsoft\Windows\Defender</c> (learn.microsoft.com/previous-versions/windows/desktop/defender/msft-mpcomputerstatus;
/// <c>AMRunningMode</c>'s values: learn.microsoft.com/defender-endpoint/microsoft-defender-antivirus-compatibility, "Use
/// Windows PowerShell to confirm that antivirus protection is running"). Reached through the scripting COM API that ships
/// with Windows (<c>WbemScripting.SWbemLocator</c>, late bound), so no package is needed and a Windows service under a
/// managed service account can call it. It reads one instance and changes nothing.
/// </summary>
public sealed class WmiDefenderStatusReader : IDefenderStatusReader
{
    private const string Namespace = @"root\Microsoft\Windows\Defender";
    private const string Query = "SELECT * FROM MSFT_MpComputerStatus";
    private const int WbemConnectFlagUseMaxWait = 0x80; // the connection attempt waits at most two minutes
    private const int WbemErrNotFound = unchecked((int)0x80041002);

    /// <inheritdoc />
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A status that cannot be read is 'unknown' by design; the reason is reported, never thrown.")]
    public DefenderStatusReading Read()
    {
        if (!OperatingSystem.IsWindows())
        {
            return DefenderStatusReading.Unreadable("not Windows");
        }

        try
        {
            return ReadWindows();
        }
        catch (Exception ex)
        {
            return DefenderStatusReading.Unreadable(Classify(ex));
        }
    }

    [SupportedOSPlatform("windows")]
    private static DefenderStatusReading ReadWindows()
    {
        Type? locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator", throwOnError: false);
        if (locatorType is null)
        {
            return DefenderStatusReading.Unreadable("the WMI scripting API is not available");
        }

        var held = new List<object>();
        try
        {
            object locator = Hold(held, Activator.CreateInstance(locatorType));
            object services = Hold(held, Call(locator, "ConnectServer", ".", Namespace, null, null, null, null, WbemConnectFlagUseMaxWait));
            object set = Hold(held, Call(services, "ExecQuery", Query, "WQL", 0));
            int count = Convert.ToInt32(Get(set, "Count"), CultureInfo.InvariantCulture);
            if (count < 1)
            {
                return DefenderStatusReading.Unreadable("MSFT_MpComputerStatus has no instance");
            }

            object instance = Hold(held, Call(set, "ItemIndex", 0));
            object properties = Hold(held, Get(instance, "Properties_"));
            return new DefenderStatusReading(
                Property(held, properties, "AMRunningMode") as string,
                Property(held, properties, "AMServiceEnabled") as bool?,
                Property(held, properties, "AntivirusEnabled") as bool?,
                Property(held, properties, "RealTimeProtectionEnabled") as bool?);
        }
        finally
        {
            for (int i = held.Count - 1; i >= 0; i--)
            {
                if (Marshal.IsComObject(held[i]))
                {
                    Marshal.FinalReleaseComObject(held[i]);
                }
            }
        }
    }

    /// <summary>A property's value, or null when the class has no such property (an older platform).</summary>
    [SupportedOSPlatform("windows")]
    private static object? Property(List<object> held, object properties, string name)
    {
        object property;
        try
        {
            property = Hold(held, Call(properties, "Item", name, 0));
        }
        catch (TargetInvocationException ex) when (ex.InnerException is COMException { ErrorCode: WbemErrNotFound })
        {
            return null;
        }

        object? value = Get(property, "Value");
        return value is DBNull ? null : value;
    }

    private static object Hold(List<object> held, object? value)
    {
        if (value is null)
        {
            throw new InvalidOperationException("WMI returned no object.");
        }

        held.Add(value);
        return value;
    }

    private static object? Call(object target, string method, params object?[] args) =>
        target.GetType().InvokeMember(method, BindingFlags.InvokeMethod, binder: null, target, args, CultureInfo.InvariantCulture);

    private static object? Get(object target, string property) =>
        target.GetType().InvokeMember(property, BindingFlags.GetProperty, binder: null, target, args: null, CultureInfo.InvariantCulture);

    private static string Classify(Exception ex)
    {
        Exception inner = ex is TargetInvocationException { InnerException: { } i } ? i : ex;
        int hr = inner.HResult;
        string what = hr switch
        {
            unchecked((int)0x80070005) or unchecked((int)0x80041003) => "access denied",
            unchecked((int)0x8004100E) => "the Defender WMI namespace is absent",
            unchecked((int)0x80041010) => "the class MSFT_MpComputerStatus is absent",
            _ => inner.GetType().Name,
        };
        return string.Create(CultureInfo.InvariantCulture, $"{what}, HRESULT 0x{hr:X8}");
    }
}

/// <summary>
/// Reads Defender's status where it applies (the registered provider is Microsoft Defender alone) and keeps the last read
/// for <see cref="RefreshInterval"/>, so a scan costs no WMI call in the common case and a change is seen within a minute.
/// Doctor asks for a fresh read. Logs a change of the classification once.
/// </summary>
public sealed class DefenderStatusMonitor(IDefenderStatusReader reader, TimeProvider time, ILogger<DefenderStatusMonitor> logger)
{
    /// <summary>Microsoft Defender's AMSI provider (its registration under <c>HKLM\SOFTWARE\Microsoft\AMSI\Providers</c>).</summary>
    public const string DefenderProviderClsid = "{2781761E-28E0-4109-99FE-B9D127C57AFE}";

    /// <summary>How long one read is used before the next (a modest interval: one WMI query a minute per worker node).</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(60);

    private readonly Lock _gate = new();
    private DefenderStatus? _last;
    private DateTimeOffset _readAt;
    private DefenderActivity? _logged;

    /// <summary>
    /// True when <paramref name="provider"/> is Microsoft Defender's provider and no other is registered. With another
    /// product's provider registered too, AMSI's answer is not Defender's alone, so Defender's status does not decide it.
    /// </summary>
    public static bool IsDefenderAlone(ScannerProvider? provider) =>
        provider is not null
        && !provider.Identity.Contains(';', StringComparison.Ordinal)
        && provider.Identity.StartsWith(DefenderProviderClsid, StringComparison.OrdinalIgnoreCase);

    /// <summary>Defender's status for <paramref name="provider"/>.</summary>
    /// <param name="provider">The provider registered now.</param>
    /// <param name="fresh">Read now rather than use a read younger than <see cref="RefreshInterval"/>.</param>
    public DefenderStatus Get(ScannerProvider? provider, bool fresh = false)
    {
        if (!IsDefenderAlone(provider))
        {
            return DefenderStatus.NotApplicable;
        }

        lock (_gate)
        {
            DateTimeOffset now = time.GetUtcNow();
            if (!fresh && _last is not null && now - _readAt < RefreshInterval)
            {
                return _last;
            }

            DefenderStatus status = DefenderStatus.Classify(reader.Read());
            _last = status;
            _readAt = now;
            if (status.Activity != _logged)
            {
                _logged = status.Activity;
                LogLevel level = status.Activity == DefenderActivity.Active ? LogLevel.Information : LogLevel.Warning;
                string text = status.Describe();
                FileScanLog.DefenderStatus(logger, level, text);
            }

            return status;
        }
    }
}
