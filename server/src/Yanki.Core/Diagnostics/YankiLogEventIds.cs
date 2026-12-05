namespace Yanki.Core.Diagnostics;

/// <summary>
/// M3: the log event id range of each wave-1 server package (m3-contracts-seams). A package numbers its
/// <c>LoggerMessage</c> events inside its own range only, so that sixteen packages never collide and an operator can
/// tell the area of an event from its id. Ids below 3000 belong to M0–M2 code and stay where they are. Logs carry no
/// token, password, personal data or message body, and no user–conversation pair (docs/m3-plan.md §4).
/// </summary>
public static class YankiLogEventIds
{
    /// <summary>m3-chat: business rules, the rule table, chat endpoint bodies (3000–3099).</summary>
    public const int ChatFirst = 3000;

    /// <summary>m3-teams: team and channel use cases and SQL (3100–3199).</summary>
    public const int TeamsFirst = 3100;

    /// <summary>m3-users: the user directory (3200–3299).</summary>
    public const int UsersFirst = 3200;

    /// <summary>m3-message-data: the message SQL paths (3300–3399).</summary>
    public const int MessageDataFirst = 3300;

    /// <summary>m3-hub: the hub's M3 requests, hints and resyncs (3400–3499; the large-gap Information line of P14 a is here).</summary>
    public const int HubFirst = 3400;

    /// <summary>m3-search-index: the index (3500–3599).</summary>
    public const int SearchIndexFirst = 3500;

    /// <summary>m3-search-node: feed, rebuild, status, <c>yanki search</c> (3600–3699).</summary>
    public const int SearchNodeFirst = 3600;

    /// <summary>m3-search-query: the search service, its listener and the api node's search path (3700–3799).</summary>
    public const int SearchQueryFirst = 3700;

    /// <summary>m3-ops: metrics writer, client error intake, retention, loss audit (3800–3899).</summary>
    public const int OperationsFirst = 3800;

    /// <summary>m3-admin-api: the admin endpoints (3900–3999).</summary>
    public const int AdminFirst = 3900;

    /// <summary>m4-files-store: the blob store, the share probe and its record (4000–4099).</summary>
    public const int FilesStoreFirst = 4000;

    /// <summary>Ids per range.</summary>
    public const int RangeSize = 100;
}
