using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;

namespace Yanki.Files.Scanning;

/// <summary>
/// <see cref="IMalwareScanner"/> over the Windows Antimalware Scan Interface (M4 plan T13). One AMSI context per process,
/// opened on the first scan and opened again when the registered provider changes (AMSI loads its providers when the
/// context is made, so an old context would keep scanning with the replaced provider). Two scans may run at once on the
/// context (files study: two 100 MiB scans in parallel on one context).
/// </summary>
/// <remarks>
/// <para>Documentation this rests on: AmsiInitialize, AmsiScanBuffer, AMSI_RESULT and AmsiResultIsMalware on
/// learn.microsoft.com/windows/win32/api/amsi; provider registration on learn.microsoft.com/windows/win32/amsi/dev-audience
/// ("Register your provider DLL with AMSI": an in-process COM server under <c>HKLM\SOFTWARE\Classes\CLSID\{clsid}</c>,
/// enrolled under <c>HKLM\SOFTWARE\Microsoft\AMSI\Providers\{clsid}</c>). What AMSI answers with no provider, or with a
/// disabled one, is not documented; that is why no answer of this class is ever "clean" by itself.</para>
/// <para>Only the registration is read (which providers, their names and DLLs, the DLLs' file versions); no setting of
/// the antimalware product is read or changed.</para>
/// </remarks>
public sealed class AmsiScanner : IMalwareScanner, IDisposable
{
    /// <summary>The application name given to AmsiInitialize (providers may log it).</summary>
    public const string ApplicationName = "Yanki file check";

    private const string ProvidersKey = @"SOFTWARE\Microsoft\AMSI\Providers";
    private const string ClassesKey = @"SOFTWARE\Classes\CLSID\";

    private readonly ReaderWriterLockSlim _gate = new(LockRecursionPolicy.NoRecursion);
    private IntPtr _context;
    private ScannerProvider? _contextProvider;
    private bool _disposed;
    private int _disposeStarted;

    /// <inheritdoc />
    public ScannerProvider? ReadProvider() => OperatingSystem.IsWindows() ? ReadRegistration() : null;

    /// <inheritdoc />
    public ScanResult Scan(ScanBuffer buffer, string contentName)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentException.ThrowIfNullOrEmpty(contentName);
        if (!OperatingSystem.IsWindows())
        {
            return new ScanResult(ScanVerdict.Error, unchecked((int)0x80004001), 0); // E_NOTIMPL
        }

        ScannerProvider? provider = ReadRegistration();
        if (provider is null)
        {
            // No provider: whatever AMSI would answer is not a scan.
            return new ScanResult(ScanVerdict.Error, unchecked((int)0x80004005), 0); // E_FAIL
        }

        int hr = EnsureContext(provider);
        if (hr != 0)
        {
            return new ScanResult(ScanVerdict.Error, hr, 0);
        }

        _gate.EnterReadLock();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            hr = NativeMethods.AmsiScanBuffer(_context, buffer.Address, checked((uint)buffer.Length), contentName, IntPtr.Zero, out int result);
            return new ScanResult(AmsiResults.Interpret(hr, result), hr, result);
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // Idempotent: the container disposes the instance once per registration that hands it out.
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        _gate.EnterWriteLock();
        try
        {
            _disposed = true;
            CloseContext();
        }
        finally
        {
            _gate.ExitWriteLock();
        }

        _gate.Dispose();
    }

    /// <summary>
    /// Reads the registered providers: for each CLSID enrolled under <c>AMSI\Providers</c>, its display name, its DLL's
    /// file name and file version. Null when none is enrolled. A provider whose DLL or version cannot be read is reported
    /// with version <c>unknown</c>, which no proof matches (<see cref="ScannerProofs"/>).
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static ScannerProvider? ReadRegistration()
    {
        var entries = new List<(string Clsid, string Name, string Version)>();
        using (RegistryKey? providers = Registry.LocalMachine.OpenSubKey(ProvidersKey))
        {
            if (providers is null)
            {
                return null;
            }

            foreach (string clsid in providers.GetSubKeyNames())
            {
                entries.Add(ReadOne(clsid));
            }
        }

        if (entries.Count == 0)
        {
            return null;
        }

        entries.Sort(static (a, b) => string.CompareOrdinal(a.Clsid, b.Clsid));
        string identity = string.Join(';', entries.Select(static e => e.Clsid + " " + e.Name));
        string version = string.Join(';', entries.Select(static e => e.Version));
        return new ScannerProvider(Fit(identity, ScannerProvider.MaxIdentityLength), Fit(version, ScannerProvider.MaxVersionLength));
    }

    [SupportedOSPlatform("windows")]
    private static (string Clsid, string Name, string Version) ReadOne(string clsid)
    {
        string name = "?";
        string version = ScannerProofs.UnknownVersion;
        using RegistryKey? server = Registry.LocalMachine.OpenSubKey(ClassesKey + clsid);
        if (server is not null)
        {
            name = server.GetValue(null) as string ?? "?";
            using RegistryKey? inproc = server.OpenSubKey("InprocServer32");
            if (inproc?.GetValue(null) is string path && path.Length > 0)
            {
                version = DllVersion(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')));
            }
        }

        return (clsid.ToUpperInvariant(), name.Trim(), version);
    }

    private static string DllVersion(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return ScannerProofs.UnknownVersion;
            }

            FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
            string fileVersion = string.Create(
                CultureInfo.InvariantCulture,
                $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}");
            return fileVersion == "0.0.0.0" ? ScannerProofs.UnknownVersion : fileVersion + " " + Path.GetFileName(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return ScannerProofs.UnknownVersion;
        }
    }

    /// <summary>
    /// Keeps a stored value within its column. A value that does not fit is replaced by a digest of all of it (a change
    /// anywhere still changes it), never cut (a cut could hide the change that makes a proof stale).
    /// </summary>
    internal static string Fit(string value, int max)
    {
        if (value.Length <= max)
        {
            return value;
        }

        string digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        string prefix = "sha256:";
        return prefix + digest[..Math.Min(digest.Length, max - prefix.Length)];
    }

    private int EnsureContext(ScannerProvider provider)
    {
        _gate.EnterReadLock();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_context != IntPtr.Zero && provider == _contextProvider)
            {
                return 0;
            }
        }
        finally
        {
            _gate.ExitReadLock();
        }

        _gate.EnterWriteLock();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_context != IntPtr.Zero && provider == _contextProvider)
            {
                return 0;
            }

            CloseContext();
            int hr = NativeMethods.AmsiInitialize(ApplicationName, out IntPtr context);
            if (hr != 0)
            {
                return hr;
            }

            _context = context;
            _contextProvider = provider;
            return 0;
        }
        finally
        {
            _gate.ExitWriteLock();
        }
    }

    private void CloseContext()
    {
        if (_context != IntPtr.Zero)
        {
            NativeMethods.AmsiUninitialize(_context);
            _context = IntPtr.Zero;
            _contextProvider = null;
        }
    }

    private static class NativeMethods
    {
        [DllImport("amsi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern int AmsiInitialize(string appName, out IntPtr amsiContext);

        [DllImport("amsi.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern void AmsiUninitialize(IntPtr amsiContext);

        [DllImport("amsi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern int AmsiScanBuffer(
            IntPtr amsiContext,
            IntPtr buffer,
            uint length,
            string contentName,
            IntPtr amsiSession,
            out int result);
    }
}
