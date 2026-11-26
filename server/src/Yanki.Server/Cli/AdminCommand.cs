using System.CommandLine;
using System.Security.Principal;
using Yanki.Identity.Admin;
using Yanki.Server.Hosting;

namespace Yanki.Server.Cli;

/// <summary>
/// <c>yanki admin grant|revoke &lt;upn&gt;</c> — the emergency org_admin grant of decision K9, for the
/// first installation and for when the directory group cannot be used. Only an elevated local
/// administrator may run it; the change and its audit row are one transaction (docs/admin-api.md).
/// </summary>
internal static class AdminCommand
{
    /// <summary>Which way the grant goes.</summary>
    internal enum GrantChange
    {
        Grant = 0,
        Remove = 1,
    }

    /// <summary>Builds the <c>admin</c> command with its subcommands.</summary>
    /// <param name="arguments">Maps a parse result to the host arguments, shared with the other commands.</param>
    public static Command Create(Func<ParseResult, HostStartupArguments> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var grantUpn = new Argument<string>("upn") { Description = "User principal name of the user, e.g. user@corp.example." };
        var grant = new Command(
            "grant",
            "Grant org_admin to a user, independently of the directory admin group. Requires an elevated local administrator.")
        {
            grantUpn,
        };
        grant.SetAction((parseResult, token) => RunAsync(
            arguments(parseResult), GrantChange.Grant, parseResult.GetValue(grantUpn)!, IsElevatedLocalAdministrator, token));

        var revokeUpn = new Argument<string>("upn") { Description = "User principal name of the user." };
        var revoke = new Command(
            "revoke",
            "Remove a grant made with 'admin grant'. org_admin from the directory group is managed in the directory.")
        {
            revokeUpn,
        };
        revoke.SetAction((parseResult, token) => RunAsync(
            arguments(parseResult), GrantChange.Remove, parseResult.GetValue(revokeUpn)!, IsElevatedLocalAdministrator, token));

        var admin = new Command("admin", "Emergency administration of the org_admin role.");
        admin.Subcommands.Add(grant);
        admin.Subcommands.Add(revoke);
        return admin;
    }

    /// <summary>Runs one grant change.</summary>
    /// <param name="arguments">Host arguments (configuration, data directory).</param>
    /// <param name="change">Grant or remove.</param>
    /// <param name="userPrincipalName">The user's UPN.</param>
    /// <param name="isLocalAdministrator">The privilege check; tests substitute it.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns><see cref="ExitCode.Success"/> when the grant is now as requested.</returns>
    internal static async Task<int> RunAsync(
        HostStartupArguments arguments,
        GrantChange change,
        string userPrincipalName,
        Func<bool> isLocalAdministrator,
        CancellationToken cancellationToken)
    {
        if (!isLocalAdministrator())
        {
            await Console.Error.WriteLineAsync(
                "yanki admin must be run by a local administrator from an elevated prompt.");
            return ExitCode.Failure;
        }

        if (string.IsNullOrWhiteSpace(userPrincipalName))
        {
            await Console.Error.WriteLineAsync("A user principal name is required.");
            return ExitCode.Failure;
        }

        var builder = YankiHostFactory.CreateBuilder(arguments);
        Modules.AddModules(builder);
        await using var app = builder.Build();

        var grants = app.Services.GetRequiredService<OrgAdminGrants>();
        string? operatorSid = OperatorSid();

        OrgAdminGrantResult result = change == GrantChange.Grant
            ? await grants.GrantAsync(userPrincipalName, operatorSid, cancellationToken)
            : await grants.RemoveGrantAsync(userPrincipalName, operatorSid, cancellationToken);

        switch (result.Outcome)
        {
            case OrgAdminGrantOutcome.UserNotFound:
                await Console.Error.WriteLineAsync(
                    "No user has that login name. Users appear after a directory sync or their first sign-in.");
                return ExitCode.Failure;
            case OrgAdminGrantOutcome.Ambiguous:
                await Console.Error.WriteLineAsync("That login name exists in more than one home domain; nothing was changed.");
                return ExitCode.Failure;
        }

        string state = change == GrantChange.Grant ? "granted" : "not granted";
        Console.WriteLine(result.Outcome == OrgAdminGrantOutcome.Changed
            ? $"User {result.UserId:D}: emergency org_admin is now {state} (audited)."
            : $"User {result.UserId:D}: emergency org_admin was already {state}; nothing changed.");

        if (!result.IsActive)
        {
            Console.WriteLine("Note: the user is not active, so the role gives no access until the user is active again.");
        }

        if (change == GrantChange.Remove && result.HoldsGroupAdmin)
        {
            Console.WriteLine("Note: the user still holds org_admin from the directory admin group.");
        }

        if (change == GrantChange.Grant && result.Outcome == OrgAdminGrantOutcome.Changed)
        {
            Console.WriteLine("The role applies to sessions authenticated from now on; the user may need to sign in again.");
        }

        return ExitCode.Success;
    }

    /// <summary>The SID (never the name) of the account running the command, for the audit row.</summary>
    internal static string? OperatorSid()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value;
    }

    /// <summary>True for a member of BUILTIN\Administrators running elevated (a filtered UAC token is refused).</summary>
    internal static bool IsElevatedLocalAdministrator()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}
