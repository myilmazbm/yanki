namespace Yanki.Core.Domain;

/// <summary>
/// Where a <see cref="User"/> comes from. Stored as <c>tinyint</c>.
/// </summary>
public enum IdentitySourceKind
{
    /// <summary>Local account stored in Yanki itself (bootstrap admin, bots, service accounts).</summary>
    Local = 0,

    /// <summary>Active Directory / Kerberos.</summary>
    ActiveDirectory = 1,

    /// <summary>Plain LDAP directory.</summary>
    Ldap = 2,

    /// <summary>OpenID Connect provider.</summary>
    Oidc = 3,

    /// <summary>SAML 2.0 identity provider.</summary>
    Saml = 4,
}

/// <summary>Lifecycle of a <see cref="User"/>. Stored as <c>tinyint</c>.</summary>
public enum UserState
{
    /// <summary>Can sign in and is listed in directories.</summary>
    Active = 0,

    /// <summary>Sign-in blocked, history preserved, hidden from pickers.</summary>
    Disabled = 1,

    /// <summary>Soft-deleted (tombstone kept so old messages still resolve a sender).</summary>
    Deleted = 2,
}

/// <summary>Role inside a <see cref="Team"/>. Stored as <c>tinyint</c>.</summary>
public enum TeamMemberRole
{
    Member = 0,
    Owner = 1,
}

/// <summary>Shape of a <see cref="Conversation"/>. Stored as <c>tinyint</c>.</summary>
public enum ConversationType
{
    /// <summary>Exactly two members, backed by a <see cref="DmPair"/> row.</summary>
    Dm = 0,

    /// <summary>Ad-hoc multi-party conversation without a team.</summary>
    Group = 1,

    /// <summary>Channel owned by a <see cref="Team"/>.</summary>
    Channel = 2,
}

/// <summary>Role inside a <see cref="Conversation"/>. Stored as <c>tinyint</c>.</summary>
public enum ConversationRole
{
    Member = 0,
    Admin = 1,
    Owner = 2,
}

/// <summary>Per-member notification preference. Stored as <c>tinyint</c>.</summary>
public enum NotifyLevel
{
    /// <summary>Notify on every message.</summary>
    All = 0,

    /// <summary>Notify only on @mentions and thread replies.</summary>
    Mentions = 1,

    /// <summary>Never notify (still counted as unread).</summary>
    None = 2,
}

/// <summary>Kind of a <see cref="Message"/>. Stored as <c>tinyint</c>.</summary>
public enum MessageKind
{
    /// <summary>Human text message; <see cref="Message.Body"/> holds the rich text.</summary>
    Text = 0,

    /// <summary>Machine generated notice (member joined, topic changed...). Rendered from <see cref="Message.Metadata"/>.</summary>
    System = 1,

    /// <summary>Message whose payload is one or more <see cref="Attachment"/> rows.</summary>
    File = 2,

    /// <summary>Call summary card (started / missed / ended), linked to a <see cref="Call"/>.</summary>
    Call = 3,
}

/// <summary>
/// State of an <see cref="Attachment"/> after its upload completed (M4 plan T8, T10, T13; K5). Stored as <c>tinyint</c>.
/// The numbers are the wire's <c>AttachmentState</c> (frames.proto: 0 scanning, 1 clean, 2 harmful, 3 failed, 4 not
/// scanned); no other value is stored. <see cref="Clean"/> is always downloadable; <see cref="Skipped"/> only while the file
/// policy allows unscanned downloads (K5), which the download route reads on each request, so a policy change applies to
/// files already stored; every other state is refused on every path. Every state but <see cref="Pending"/> is final.
/// </summary>
public enum ScanStatus
{
    /// <summary>Completed; the content check (and the scan, when scanning is on) has not finished yet. Not downloadable.</summary>
    Pending = 0,

    /// <summary>Every part matched its recorded hash and a node holding a valid scanner proof found no threat.</summary>
    Clean = 1,

    /// <summary>
    /// Harmful ("zararlı"): the scanner reported malware, or the file system refused the content as infected (the
    /// server's own real-time protection). The content is deleted; the row and its audit line stay.
    /// </summary>
    Infected = 2,

    /// <summary>
    /// Could not be scanned ("taranamadı"): a part did not match its recorded hash, the scan failed, timed out or its
    /// job was dead-lettered, or the content disappeared from a reachable share (<see cref="Attachment.ScanDetail"/>
    /// says which). Permanent; never downloadable.
    /// </summary>
    Failed = 3,

    /// <summary>
    /// Not scanned ("taranmadı", the wire's <c>NOT_SCANNED</c>): scanning is off, or the node had no valid scanner proof
    /// (T13 (b)) and the provider reported nothing. Downloadable, and marked so everywhere, only while the file policy
    /// allows unscanned downloads (K5).
    /// </summary>
    Skipped = 4,
}

/// <summary>Why an <see cref="Attachment"/> ended <see cref="ScanStatus.Failed"/> or <see cref="ScanStatus.Skipped"/>. Stored as <c>tinyint</c>.</summary>
public enum ScanDetail
{
    /// <summary>A part's SHA-256 did not match its <see cref="UploadPart"/> row, or the file's length did not match (T8).</summary>
    PartMismatch = 0,

    /// <summary>The scanner returned an error.</summary>
    ScannerError = 1,

    /// <summary>The scan did not finish within its time (T13).</summary>
    TimedOut = 2,

    /// <summary>The scan job was dead-lettered.</summary>
    DeadLettered = 3,

    /// <summary>The node held no valid scanner proof (T13 (b)).</summary>
    NoProof = 4,

    /// <summary>Scanning is off (<c>Yanki:Files:ScanWithAmsi</c>).</summary>
    ScanningOff = 5,

    /// <summary>
    /// The content disappeared from a share that was reachable: a recorded part, the assembled file or the stored file is
    /// simply not there (m4-files-av; the server's real-time protection may have removed it). Ends the upload at once.
    /// </summary>
    ContentMissing = 6,
}

/// <summary>What an <see cref="Attachment"/> or <see cref="UploadSession"/> holds. Stored as <c>tinyint</c>.</summary>
public enum AttachmentKind
{
    /// <summary>A file a user attaches to a message.</summary>
    File = 0,

    /// <summary>The thumbnail the sending client made for a file (K12, T9), tied to it by <see cref="Attachment.ThumbnailOf"/>.</summary>
    Thumbnail = 1,
}

/// <summary>The step of a file share check (<see cref="FileShareCheck"/>, <c>yanki doctor</c>). Stored as <c>tinyint</c>.</summary>
public enum ShareProbeStep
{
    /// <summary>The configured root is missing or unreachable.</summary>
    Root = 0,

    /// <summary>Creating and writing an object.</summary>
    Write = 1,

    /// <summary>Flushing it to stable storage.</summary>
    Flush = 2,

    /// <summary>Renaming (moving) it.</summary>
    Rename = 3,

    /// <summary>Reading it back.</summary>
    Read = 4,

    /// <summary>Deleting it.</summary>
    Delete = 5,

    /// <summary>The check did not finish in time.</summary>
    Timeout = 6,
}

/// <summary>State of an <see cref="UploadSession"/>. Stored as <c>tinyint</c>.</summary>
public enum UploadSessionState
{
    /// <summary>Parts are being received.</summary>
    Open = 0,

    /// <summary>Completed: the <see cref="Attachment"/> row with the same id exists.</summary>
    Completed = 1,

    /// <summary>Cancelled by the uploader; the temporary object is removed by the sweeper.</summary>
    Cancelled = 2,
}

/// <summary>Kind of a <see cref="Call"/>. Stored as <c>tinyint</c>; the numbers are those of the first migration.</summary>
public enum CallKind
{
    /// <summary>A ringing call in a 1:1 (DM) conversation.</summary>
    Direct = 0,

    /// <summary>A ringing call in a group conversation whose member count is at most the ring limit (K8).</summary>
    Group = 1,

    /// <summary>
    /// A meeting (T9): never rings; bound to a conversation of any kind, or opened by a link and bound to none
    /// (<see cref="Call.ConversationId"/> null, <see cref="Call.LinkSecret"/> set).
    /// </summary>
    Meeting = 2,
}

/// <summary>
/// Lifecycle of a <see cref="Call"/> (T3): ringing, then active, then ended; a meeting starts active. Stored as
/// <c>tinyint</c>. How a call ended is <see cref="CallOutcome"/>, written once with the end.
/// </summary>
/// <remarks>
/// The values 3 (missed), 4 (declined) and 5 (failed) of the first migration are retired (M5, m5-schema): they are
/// outcomes, not states, no code ever wrote them, and they are never reused. Every filter "the call lives" is
/// <c>state &lt; 2</c>.
/// </remarks>
public enum CallState
{
    /// <summary>The call rings; <see cref="Call.RingDeadline"/> is set.</summary>
    Ringing = 0,

    /// <summary>Someone answered (or the meeting was opened); media flows.</summary>
    Active = 1,

    /// <summary>The call is over; <see cref="Call.Outcome"/> says how. Terminal.</summary>
    Ended = 2,
}

/// <summary>How a <see cref="Call"/> ended (T3). Stored as <c>tinyint</c> in <c>calls.outcome</c>.</summary>
public enum CallOutcome
{
    /// <summary>The call lives (state ringing or active).</summary>
    None = 0,

    /// <summary>It was active and ended normally.</summary>
    Completed = 1,

    /// <summary>The ring ran out before anyone answered.</summary>
    Missed = 2,

    /// <summary>In a 1:1 call the other person declined; in a group every rung member declined.</summary>
    Declined = 3,

    /// <summary>The caller gave up while it rang.</summary>
    Cancelled = 4,

    /// <summary>No media node could take it, or the media side ended it abnormally.</summary>
    Failed = 5,
}

/// <summary>
/// Lifecycle of a <see cref="CallParticipant"/>. Stored as <c>tinyint</c>; the numbers 0 to 5 are those of the first
/// migration, <see cref="Removed"/> is new in M5.
/// </summary>
public enum CallParticipantState
{
    /// <summary>Not used by M5 (kept from the first migration; never written).</summary>
    Invited = 0,

    /// <summary>Rung and not answered yet (ringing calls only).</summary>
    Ringing = 1,

    /// <summary>Holds a seat in the call (the row's seat request and session say which device).</summary>
    Joined = 2,

    /// <summary>Was in the call and left (or was taken out because the seat's session ended).</summary>
    Left = 3,

    /// <summary>Was rung and declined.</summary>
    Declined = 4,

    /// <summary>Was rung and the ring ended without an answer (ran out, cancelled, or the call ended meanwhile).</summary>
    Missed = 5,

    /// <summary>Removed by a host (T5): kept out; gets no token for this call again, from any device.</summary>
    Removed = 6,
}

/// <summary>A participant's role in a call (T9). Stored as <c>tinyint</c> in <c>call_participants.role</c>.</summary>
public enum CallParticipantRole
{
    /// <summary>Everyone in a ringing call; a member who joins a meeting that is not a webinar.</summary>
    Participant = 0,

    /// <summary>The person who started the meeting.</summary>
    Host = 1,

    /// <summary>Made co-host by the host: has the host's controls except role changes.</summary>
    Cohost = 2,

    /// <summary>The audience of a webinar: may not publish (the token says so).</summary>
    Viewer = 3,
}

/// <summary>Client platform of a <see cref="Device"/>. Stored as <c>tinyint</c>.</summary>
public enum DevicePlatform
{
    Unknown = 0,
    Web = 1,
    Windows = 2,
    MacOs = 3,
    Linux = 4,
    Android = 5,
    Ios = 6,
}

/// <summary>Push transport bound to a <see cref="Device"/>. Stored as <c>tinyint</c>.</summary>
public enum PushKind
{
    /// <summary>No push registration (web tab kept open, or push disabled).</summary>
    None = 0,

    /// <summary>Firebase Cloud Messaging (Android).</summary>
    Fcm = 1,

    /// <summary>Apple Push Notification service (iOS / macOS).</summary>
    Apns = 2,

    /// <summary>W3C Web Push (browsers).</summary>
    WebPush = 3,
}

/// <summary>Lifecycle of a <see cref="Job"/>. Stored as <c>tinyint</c>.</summary>
public enum JobState
{
    /// <summary>Waiting to be claimed once <see cref="Job.RunAt"/> is reached.</summary>
    Pending = 0,

    /// <summary>Claimed by a worker; <see cref="Job.LockedBy"/> and <see cref="Job.LockedAt"/> are set.</summary>
    Running = 1,

    /// <summary>Finished successfully.</summary>
    Succeeded = 2,

    /// <summary>Exhausted <see cref="Job.MaxAttempts"/>; dead-lettered for an operator to inspect.</summary>
    Dead = 3,

    /// <summary>Cancelled before it ran.</summary>
    Cancelled = 4,
}

/// <summary>Lifecycle of a <see cref="FederationPeer"/>. Stored as <c>tinyint</c>.</summary>
public enum FederationPeerState
{
    Pending = 0,
    Active = 1,
    Suspended = 2,
    Revoked = 3,
}

/// <summary>Who can see and join a channel (M3, T6, K4). Stored as <c>tinyint</c>; null for DMs and groups.</summary>
public enum ChannelVisibility
{
    /// <summary>Listed to every team member; a team member joins by adding themself.</summary>
    Public = 0,

    /// <summary>Listed to its members (and to the team owner and org admins, by name only); joined by invitation.</summary>
    Private = 1,
}

/// <summary>Kind of a <see cref="MessageChange"/>. Stored as <c>tinyint</c>.</summary>
public enum MessageChangeKind
{
    /// <summary>The body or the mention list changed.</summary>
    Edit = 0,

    /// <summary>The message was deleted, by its sender or by a moderator.</summary>
    Delete = 1,
}
