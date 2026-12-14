namespace Yanki.Core.Calls;

/// <summary>
/// M5 (m5-schema): the bounds the schema and the settings of calls take from the shared vocabulary. The wire's own
/// constants are <c>CallContract</c>'s (m5-contracts); where both name a bound they are the same number.
/// </summary>
public static class CallBounds
{
    /// <summary>A link meeting's secret: 32 random bytes (carried in the link in base64url; P4).</summary>
    public const int LinkSecretLength = 32;

    /// <summary>
    /// A meeting's title, in UTF-16 units: bounded like a group conversation's name (<c>conversations.title</c>,
    /// <c>Yanki:Chat:MaxGroupTitleLength</c> code points, at most 1,000, so at most 2,000 UTF-16 units).
    /// </summary>
    public const int TitleMaxUnits = 2_000;

    /// <summary>Ring length (T1, T3): default in seconds.</summary>
    public const int DefaultRingSeconds = 30;

    /// <summary>Ring length: the smallest allowed setting, in seconds.</summary>
    public const int MinRingSeconds = 10;

    /// <summary>Ring length: the largest allowed setting, in seconds.</summary>
    public const int MaxRingSeconds = 120;

    /// <summary>K8: a group rings only while its member count is at most this many (default of the setting).</summary>
    public const int DefaultRingLimit = 8;

    /// <summary>T9: the most people joined to one call at once (default of the setting, until Spike A says otherwise).</summary>
    public const int DefaultParticipantLimit = 50;
}
