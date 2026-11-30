using Microsoft.Extensions.Logging;
using Yanki.Core.Diagnostics;

namespace Yanki.Realtime.Hub.Delivery;

/// <summary>
/// M3 log lines of the hub (event ids <see cref="YankiLogEventIds.HubFirst"/> to +99). None carries a message body, a
/// token, a user id or a (user, conversation) pair; every line here is rate-gated or once per incident.
/// </summary>
internal static partial class HubLog
{
    /// <summary>
    /// P14 (a): a sequencer gap above the fill limit (1,000 seq) ends in <c>ResyncRequired</c> for the conversation's
    /// local recipients. At Information, at most one line per interval with the number of lines suppressed since the
    /// last one, so a killed process still leaves the trace that a debug line did not.
    /// </summary>
    [LoggerMessage(EventId = YankiLogEventIds.HubFirst, Level = LogLevel.Information,
        Message = "A sequencer gap of {Missing} messages is beyond the fill limit of {Limit}; the conversation's local recipients were asked to resync ({Suppressed} more since the last line).")]
    public static partial void GapTooLarge(ILogger logger, long missing, int limit, long suppressed);
}
