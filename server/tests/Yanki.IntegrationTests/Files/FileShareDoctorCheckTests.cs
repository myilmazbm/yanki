using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using Yanki.Data;
using Yanki.Files;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Files;

/// <summary>
/// <c>yanki doctor</c>'s <c>files-share</c> check (M4 exit criterion 10) against a folder that is there, one that is missing
/// and one this account may not write, with the service's own record read from SQL.
/// </summary>
public sealed class FileShareDoctorCheckTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>, IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "yanki-tests", "share-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [RequiresSqlServerFact]
    public async Task A_share_that_is_there_is_ok_once_the_service_recorded_a_passing_check()
    {
        Directory.CreateDirectory(_root);
        (FileShareDoctorCheck check, FileShareCheckStore records, string nodeId) = Create(_root);

        // This identity can use the share, but the service has not recorded its own check: a warning.
        DoctorResult beforeService = await check.RunAsync(CancellationToken.None);
        Assert.Equal(DoctorSeverity.Warning, beforeService.Severity);

        var store = new ShareBlobStore(_root);
        FileShareProbeResult serviceCheck = await FileShareProbe.RunAsync(store, CancellationToken.None);
        Assert.True(serviceCheck.Available);
        await records.WriteAsync(nodeId, @"EXAMPLE\yanki-svc$", serviceCheck, CancellationToken.None);

        DoctorResult ok = await check.RunAsync(CancellationToken.None);
        Assert.Equal(DoctorSeverity.Ok, ok.Severity);
        Assert.Equal(@"EXAMPLE\yanki-svc$", ok.Details!["serviceIdentity"]);
        Assert.Empty(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)); // the probe cleans up

        // The service's own identity failing is an error even when doctor's identity passes.
        await records.WriteAsync(
            nodeId,
            @"EXAMPLE\yanki-svc$",
            new FileShareProbeResult(false, Core.Domain.ShareProbeStep.Write, unchecked((int)0x80070005), TimeSpan.Zero, "denied"),
            CancellationToken.None);
        DoctorResult serviceDenied = await check.RunAsync(CancellationToken.None);
        Assert.Equal(DoctorSeverity.Error, serviceDenied.Severity);
        Assert.Equal("Write", serviceDenied.Details!["serviceFailedStep"]);
    }

    [RequiresSqlServerFact]
    public async Task A_missing_share_is_an_error_at_the_root_step()
    {
        (FileShareDoctorCheck check, _, _) = Create(Path.Combine(_root, "missing"));

        DoctorResult result = await check.RunAsync(CancellationToken.None);

        Assert.Equal(DoctorSeverity.Error, result.Severity);
        Assert.Equal("Root", result.Details!["failedStep"]);
        Assert.False(Directory.Exists(Path.Combine(_root, "missing")));
    }

    [RequiresSqlServerFact]
    public async Task A_share_this_account_may_not_write_is_an_error_at_the_write_step()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // ACLs: the server runs on Windows only.
        }

        Directory.CreateDirectory(_root);
        (FileShareDoctorCheck check, _, _) = Create(_root);

        FileSystemAccessRule deny = DenyWrites(_root);
        try
        {
            if (!DenyTakesEffect(_root))
            {
                // A process with SeRestorePrivilege enabled (some elevated shells) is not stopped by a deny entry. There the
                // folder the probe writes into is taken by a file instead, which fails the same step.
                RemoveRule(_root, deny);
                await File.WriteAllBytesAsync(Path.Combine(_root, "probe"), []);
            }

            DoctorResult result = await check.RunAsync(CancellationToken.None);

            Assert.Equal(DoctorSeverity.Error, result.Severity);
            Assert.Equal("Write", result.Details!["failedStep"]);
        }
        finally
        {
            RemoveRule(_root, deny);
        }
    }

    private (FileShareDoctorCheck Check, FileShareCheckStore Records, string NodeId) Create(string root)
    {
        string nodeId = "doctor-" + Guid.NewGuid().ToString("N")[..8];
        INodeInfo node = NodeInfo.Create(new NodeOptions { Id = nodeId, Roles = "api" }, TimeProvider.System);
        var records = new FileShareCheckStore(fixture.Resolve<SqlConnectionSource>());
        var check = new FileShareDoctorCheck(
            new ShareBlobStore(root),
            Options.Create(new FilesOptions { ShareUnc = root }),
            node,
            records);
        return (check, records, nodeId);
    }

    private static bool DenyTakesEffect(string root)
    {
        string probe = Path.Combine(root, "deny-check");
        try
        {
            Directory.CreateDirectory(probe);
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }

        Directory.Delete(probe);
        return false;
    }

    [SupportedOSPlatform("windows")]
    private static FileSystemAccessRule DenyWrites(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var rule = new FileSystemAccessRule(
            identity.User!,
            FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories,
            AccessControlType.Deny);
        var directory = new DirectoryInfo(path);
        DirectorySecurity security = directory.GetAccessControl();
        security.AddAccessRule(rule);
        directory.SetAccessControl(security);
        return rule;
    }

    [SupportedOSPlatform("windows")]
    private static void RemoveRule(string path, FileSystemAccessRule rule)
    {
        var directory = new DirectoryInfo(path);
        DirectorySecurity security = directory.GetAccessControl();
        security.RemoveAccessRule(rule);
        directory.SetAccessControl(security);
    }
}
