using Yanki.Core.Conversations;
using Yanki.Core.Identity;
using Yanki.Core.Sessions;
using Yanki.Identity.Authorization;

namespace Yanki.UnitTests.Identity.Admin;

/// <summary>The decision table of <see cref="Authz"/>: default deny, org_admin needs the session and the database.</summary>
public sealed class AuthzTests
{
    private static readonly Guid UserId = Guid.NewGuid();

    public static TheoryData<AuthzAction> OrgAdminActions =>
    [
        AuthzAction.IdentitySourcesRead,
        AuthzAction.IdentitySourcesWrite,
        AuthzAction.DirectorySyncTrigger,
        AuthzAction.SessionsRead,
        AuthzAction.SessionsRevoke,
    ];

    [Theory]
    [MemberData(nameof(OrgAdminActions))]
    public async Task An_org_admin_confirmed_by_the_database_may_do_every_M1_action(AuthzAction action)
    {
        var lookup = new FakeLookup(isOrgAdmin: true);
        Assert.True(await new Authz(lookup, NoMembership.Instance).IsAllowedAsync(Principal(isOrgAdmin: true), action, CancellationToken.None));
        Assert.Equal([UserId], lookup.Asked);
    }

    [Theory]
    [MemberData(nameof(OrgAdminActions))]
    public async Task Without_the_session_flag_nothing_is_allowed_and_the_database_is_not_asked(AuthzAction action)
    {
        var lookup = new FakeLookup(isOrgAdmin: true);
        Assert.False(await new Authz(lookup, NoMembership.Instance).IsAllowedAsync(Principal(isOrgAdmin: false), action, CancellationToken.None));
        Assert.Empty(lookup.Asked);
    }

    [Theory]
    [MemberData(nameof(OrgAdminActions))]
    public async Task Without_the_database_confirming_nothing_is_allowed(AuthzAction action)
    {
        Assert.False(await new Authz(new FakeLookup(isOrgAdmin: false), NoMembership.Instance).IsAllowedAsync(Principal(isOrgAdmin: true), action, CancellationToken.None));
    }

    [Fact]
    public async Task An_action_no_role_grants_and_a_missing_principal_are_refused()
    {
        var authz = new Authz(new FakeLookup(isOrgAdmin: true), NoMembership.Instance);
        Assert.False(await authz.IsAllowedAsync(Principal(isOrgAdmin: true), (AuthzAction)999, CancellationToken.None));
        Assert.False(await authz.IsAllowedAsync(null!, AuthzAction.IdentitySourcesRead, CancellationToken.None));
    }

    [Fact]
    public async Task A_failing_lookup_is_an_error_not_an_allow()
    {
        var authz = new Authz(new FakeLookup(isOrgAdmin: true) { Fail = true }, NoMembership.Instance);
        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await authz.IsAllowedAsync(Principal(isOrgAdmin: true), AuthzAction.SessionsRevoke, CancellationToken.None));
    }

    private static SessionPrincipal Principal(bool isOrgAdmin) =>
        new(Guid.NewGuid(), UserId, "corp.example", DeviceId: null, "Test", isOrgAdmin);

    /// <summary>The org_admin actions never read conversation membership.</summary>
    private sealed class NoMembership : IConversationMembership
    {
        public static readonly NoMembership Instance = new();

        public ValueTask<ConversationMembership?> GetAsync(Guid conversationId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<ConversationMembership?> GetAtLeastAsync(Guid conversationId, long minMembersRev, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ConversationMembership? TryGetCached(Guid conversationId) => throw new NotSupportedException();

        public void Invalidate(Guid conversationId, long membersRev) => throw new NotSupportedException();
    }

    private sealed class FakeLookup(bool isOrgAdmin) : IOrgAdminLookup
    {
        public List<Guid> Asked { get; } = [];

        public bool Fail { get; init; }

        public ValueTask<bool> IsEffectiveOrgAdminAsync(Guid userId, CancellationToken cancellationToken)
        {
            Asked.Add(userId);
            return Fail ? throw new InvalidOperationException("SQL is down.") : ValueTask.FromResult(isOrgAdmin);
        }
    }
}
