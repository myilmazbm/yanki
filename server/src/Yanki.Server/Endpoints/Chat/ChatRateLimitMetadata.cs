namespace Yanki.Server.Endpoints.Chat;

/// <summary>
/// The per-user bucket an endpoint draws from (docs/protocol.md "Sınırlar ve hız", owner decision pending:
/// K9). Endpoint metadata only: the buckets are not ASP.NET rate-limiter policies, because the protocol
/// orders the bucket after checks that must not spend it (an existing DM or the same group key answers
/// <c>200</c> without touching the bucket). The handler (m2-chat) reads this metadata, or knows its bucket,
/// and answers <c>429 rate_limited</c> with <c>Retry-After</c> at the documented step.
/// </summary>
/// <param name="Bucket">The bucket.</param>
public sealed record ChatRateLimitMetadata(ChatRateBucket Bucket);

/// <summary>Per-user HTTP buckets of the chat API (sizes in <c>ChatOptions</c>).</summary>
public enum ChatRateBucket
{
    /// <summary>New conversations (<c>201</c> only): <c>ChatOptions.ConversationCreatesPerMinute</c>.</summary>
    ConversationCreate = 0,

    /// <summary>Member-add requests: <c>ChatOptions.MemberAddsPerMinute</c>.</summary>
    MemberAdd = 1,
}
