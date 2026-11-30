using Yanki.Core.Conversations;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Identity.Authorization;

namespace Yanki.UnitTests.Identity;

/// <summary>
/// The rule table of T5 against the protocol's role tables (docs/protocol.md "Takımlar ve kanallar": the action table,
/// "Yetki", P4, P13 (a); "Silme (M3)"; "Mention ve sayaçlar (T4)"; K9 for the M2 group rows). Each row below is one
/// sentence of the protocol, written as who asks and what the text answers; the table must give the same answer through
/// the comparison every batch applies (<see cref="Authz.Permits"/>). m3-teams builds on this table, so a row left at
/// "deny" by oversight shows here.
/// </summary>
public sealed class ConversationRuleTableTests
{
    private static readonly IAuthz Rules = new Authz(new NoOrgAdmins(), new NoMemberships());

    /// <summary>Who asks: the stored role (null = not a member) and whether the caller owns the channel's team.</summary>
    public enum Caller
    {
        Member,
        Admin,
        Owner,
        MemberWhoOwnsTheTeam,
        NonMemberWhoOwnsTheTeam,
        NonMember,
    }

    public static TheoryData<string, ConversationAction, ConversationType, Caller, bool> ProtocolRows => new()
    {
        // "kanal adı, konu, arşiv": effective role owner or admin; the team owner without membership too.
        { "channel object: member", ConversationAction.UpdateChannel, ConversationType.Channel, Caller.Member, false },
        { "channel object: admin", ConversationAction.UpdateChannel, ConversationType.Channel, Caller.Admin, true },
        { "channel object: owner", ConversationAction.UpdateChannel, ConversationType.Channel, Caller.Owner, true },
        { "channel object: team owner as member", ConversationAction.UpdateChannel, ConversationType.Channel, Caller.MemberWhoOwnsTheTeam, true },
        { "channel object: team owner without membership", ConversationAction.UpdateChannel, ConversationType.Channel, Caller.NonMemberWhoOwnsTheTeam, true },
        { "channel object: outsider", ConversationAction.UpdateChannel, ConversationType.Channel, Caller.NonMember, false },
        { "channel object: not in a group", ConversationAction.UpdateChannel, ConversationType.Group, Caller.Owner, false },

        // "kanala üye ekleme, başkasını kanaldan çıkarma": channel membership and owner or admin (P4: 403 for a non-member team owner).
        { "channel members: member", ConversationAction.ManageChannelMembers, ConversationType.Channel, Caller.Member, false },
        { "channel members: admin", ConversationAction.ManageChannelMembers, ConversationType.Channel, Caller.Admin, true },
        { "channel members: owner", ConversationAction.ManageChannelMembers, ConversationType.Channel, Caller.Owner, true },
        { "channel members: team owner as member", ConversationAction.ManageChannelMembers, ConversationType.Channel, Caller.MemberWhoOwnsTheTeam, true },
        { "channel members: team owner without membership", ConversationAction.ManageChannelMembers, ConversationType.Channel, Caller.NonMemberWhoOwnsTheTeam, false },

        // "kanal yöneticisi rolünü verme ve geri alma": channel membership and effective role owner (P13 b).
        { "channel admin role: admin", ConversationAction.SetChannelAdmin, ConversationType.Channel, Caller.Admin, false },
        { "channel admin role: owner", ConversationAction.SetChannelAdmin, ConversationType.Channel, Caller.Owner, true },
        { "channel admin role: team owner as member", ConversationAction.SetChannelAdmin, ConversationType.Channel, Caller.MemberWhoOwnsTheTeam, true },
        { "channel admin role: team owner without membership", ConversationAction.SetChannelAdmin, ConversationType.Channel, Caller.NonMemberWhoOwnsTheTeam, false },

        // "kanalın içeriğini ve üye listesini okuma": channel membership; the non-member team owner reads nothing (404).
        { "read channel: member", ConversationAction.Read, ConversationType.Channel, Caller.Member, true },
        { "read channel: team owner without membership", ConversationAction.Read, ConversationType.Channel, Caller.NonMemberWhoOwnsTheTeam, false },
        { "read group: member", ConversationAction.Read, ConversationType.Group, Caller.Member, true },
        { "read DM: member", ConversationAction.Read, ConversationType.Dm, Caller.Member, true },
        { "read group: outsider", ConversationAction.Read, ConversationType.Group, Caller.NonMember, false },

        // "kanaldan ayrılma": a channel member (General's refusal is its own rule); K9: a group member; a DM is never left.
        { "leave channel: member", ConversationAction.Leave, ConversationType.Channel, Caller.Member, true },
        { "leave group: member", ConversationAction.Leave, ConversationType.Group, Caller.Member, true },
        { "leave DM", ConversationAction.Leave, ConversationType.Dm, Caller.Owner, false },

        // "başkasının mesajını silme (kanal)": channel membership and owner or admin; "Grupta ve DM'de yalnız gönderen siler".
        { "moderator delete: member", ConversationAction.DeleteOthersMessage, ConversationType.Channel, Caller.Member, false },
        { "moderator delete: admin", ConversationAction.DeleteOthersMessage, ConversationType.Channel, Caller.Admin, true },
        { "moderator delete: owner", ConversationAction.DeleteOthersMessage, ConversationType.Channel, Caller.Owner, true },
        { "moderator delete: team owner as member", ConversationAction.DeleteOthersMessage, ConversationType.Channel, Caller.MemberWhoOwnsTheTeam, true },
        { "moderator delete: team owner without membership", ConversationAction.DeleteOthersMessage, ConversationType.Channel, Caller.NonMemberWhoOwnsTheTeam, false },
        { "moderator delete: group owner", ConversationAction.DeleteOthersMessage, ConversationType.Group, Caller.Owner, false },
        { "moderator delete: DM", ConversationAction.DeleteOthersMessage, ConversationType.Dm, Caller.Owner, false },

        // Mention of everyone above everyoneMaxMembers: role owner or admin (in a channel the effective role, in a group the group role).
        { "everyone above threshold: channel member", ConversationAction.MentionEveryone, ConversationType.Channel, Caller.Member, false },
        { "everyone above threshold: channel admin", ConversationAction.MentionEveryone, ConversationType.Channel, Caller.Admin, true },
        { "everyone above threshold: team owner as member", ConversationAction.MentionEveryone, ConversationType.Channel, Caller.MemberWhoOwnsTheTeam, true },
        { "everyone above threshold: team owner without membership", ConversationAction.MentionEveryone, ConversationType.Channel, Caller.NonMemberWhoOwnsTheTeam, false },
        { "everyone above threshold: group owner", ConversationAction.MentionEveryone, ConversationType.Group, Caller.Owner, true },
        { "everyone above threshold: group member", ConversationAction.MentionEveryone, ConversationType.Group, Caller.Member, false },

        // K9 (M2 groups): every member adds, the owner removes others; DMs never change; channels use the channel endpoints.
        { "group add: member", ConversationAction.AddMembers, ConversationType.Group, Caller.Member, true },
        { "group remove others: member", ConversationAction.RemoveOthers, ConversationType.Group, Caller.Member, false },
        { "group remove others: owner", ConversationAction.RemoveOthers, ConversationType.Group, Caller.Owner, true },
        { "DM add", ConversationAction.AddMembers, ConversationType.Dm, Caller.Owner, false },
        { "M2 add on a channel", ConversationAction.AddMembers, ConversationType.Channel, Caller.Owner, false },
    };

    [Theory]
    [MemberData(nameof(ProtocolRows))]
    public void The_table_answers_each_protocol_row(string row, ConversationAction action, ConversationType type, Caller caller, bool expected)
    {
        (ConversationRole? stored, bool teamOwner) = caller switch
        {
            Caller.Member => ((ConversationRole?)ConversationRole.Member, false),
            Caller.Admin => (ConversationRole.Admin, false),
            Caller.Owner => (ConversationRole.Owner, false),
            Caller.MemberWhoOwnsTheTeam => (ConversationRole.Member, true),
            Caller.NonMemberWhoOwnsTheTeam => (null, true),
            _ => (null, false),
        };

        Assert.True(expected == Authz.Permits(Rules.RequiredRoles(action), type, stored, teamOwner), row);
    }

    [Theory]
    [InlineData(TeamAction.Member, TeamMemberRole.Member)] // leave, list channels, create a channel, join an open channel
    [InlineData(TeamAction.Update, TeamMemberRole.Owner)] // name and description
    [InlineData(TeamAction.AddMembers, TeamMemberRole.Owner)]
    [InlineData(TeamAction.RemoveOthers, TeamMemberRole.Owner)]
    [InlineData(TeamAction.SetRole, TeamMemberRole.Owner)]
    public void The_team_table_answers_the_protocol(TeamAction action, TeamMemberRole least) =>
        Assert.Equal(least, Rules.RequiredTeamRole(action));

    [Fact]
    public void No_action_is_left_at_deny_by_oversight_and_an_unknown_one_is_refused()
    {
        foreach (ConversationAction action in Enum.GetValues<ConversationAction>())
        {
            Assert.NotEqual(ConversationRoleRequirement.Nobody, Rules.RequiredRoles(action));
        }

        foreach (TeamAction action in Enum.GetValues<TeamAction>())
        {
            Assert.NotNull(Rules.RequiredTeamRole(action));
        }

        Assert.Equal(ConversationRoleRequirement.Nobody, Rules.RequiredRoles((ConversationAction)99));
        Assert.Null(Rules.RequiredTeamRole((TeamAction)99));
    }

    private sealed class NoOrgAdmins : IOrgAdminLookup
    {
        public ValueTask<bool> IsEffectiveOrgAdminAsync(Guid userId, CancellationToken cancellationToken) => ValueTask.FromResult(false);
    }

    private sealed class NoMemberships : IConversationMembership
    {
        public ValueTask<ConversationMembership?> GetAsync(Guid conversationId, CancellationToken cancellationToken) => ValueTask.FromResult<ConversationMembership?>(null);

        public ValueTask<ConversationMembership?> GetAtLeastAsync(Guid conversationId, long minMembersRev, CancellationToken cancellationToken) => ValueTask.FromResult<ConversationMembership?>(null);

        public ConversationMembership? TryGetCached(Guid conversationId) => null;

        public void Invalidate(Guid conversationId, long membersRev)
        {
        }
    }
}
