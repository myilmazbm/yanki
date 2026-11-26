using System.ComponentModel.DataAnnotations;

namespace Yanki.Identity.Admin;

/// <summary>Options of the identity admin API, section <see cref="IdentityConfigurationSections.Admin"/>.</summary>
public sealed class AdminOptions
{
    /// <summary>Most sessions <c>GET /api/v1/admin/users/{userId}/sessions</c> returns, newest first.</summary>
    [Range(1, 1000)]
    public int SessionListLimit { get; set; } = 200;
}
