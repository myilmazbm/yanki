using System.Collections.Concurrent;
using Yanki.Core.Search;

namespace Yanki.Search.Index;

/// <summary>
/// One conversation's searchable-through value (P20 (ea)): every seq up to <paramref name="Seq"/> that the feed applied
/// to this index is in the reader the value was published for, and <paramref name="Seq"/> is below every seq the feed
/// knows to be missing there (an open gap). 0 when nothing is.
/// </summary>
/// <param name="ConversationId">The conversation.</param>
/// <param name="Seq">The value.</param>
internal readonly record struct SearchableThrough(Guid ConversationId, long Seq);

/// <summary>
/// The searchable-through values an index handle has published, per conversation the feed applied rows for since the
/// handle was opened (P20 (ea)). Read by a query for its scopes before it acquires its reader; see
/// <see cref="Read"/> for what that guarantees.
/// </summary>
/// <remarks>
/// <para><b>Publishing.</b> The feed computes the values before it asks for a refresh (every row they count was applied
/// before the refresh started), the handle refreshes the reader, and only then stores them (<see cref="Publish"/>).
/// A value can go down: a gap the feed found later lowers it (that is always safe, see below).</para>
/// <para><b>What a query may rely on.</b> A value read before <c>Acquire</c> was published after the refresh that made its
/// rows searchable completed, and readers only move forward, so the reader acquired afterwards holds every applied row of
/// that conversation up to the value. The value may be older than the reader (rows above it may already be searchable);
/// it is never newer. A conversation absent from the map has no value (<see cref="Unknown"/>).</para>
/// <para><b>Size.</b> One entry per conversation the feed's tracker holds or keeps the highest seq of (at most twice its
/// capacity, <see cref="Feed.SearchFeedSettings.TrackerCapacity"/>): a conversation the tracker forgets is published as
/// <see cref="Unknown"/>, which removes its entry. Dropped with the handle.</para>
/// </remarks>
internal sealed class SearchableThroughMap
{
    /// <summary>The value of a conversation the node knows nothing about: the query uses the request's last seq.</summary>
    public const long Unknown = -1;

    private readonly ConcurrentDictionary<Guid, long> _values = new();

    /// <summary>Conversations with a value.</summary>
    public int Count => _values.Count;

    /// <summary>
    /// Stores values computed before the refresh that has just completed (call only after that refresh); a value of
    /// <see cref="Unknown"/> removes the conversation's entry (the feed forgot it: the query then uses the request's last
    /// seq rather than an old value that would hide its newer messages).
    /// </summary>
    public void Publish(IReadOnlyList<SearchableThrough> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (SearchableThrough value in values)
        {
            if (value.Seq == Unknown)
            {
                _values.TryRemove(value.ConversationId, out _);
            }
            else
            {
                _values[value.ConversationId] = value.Seq;
            }
        }
    }

    /// <summary>The value of one conversation, or <see cref="Unknown"/>.</summary>
    public long Get(Guid conversationId) => _values.TryGetValue(conversationId, out long seq) ? seq : Unknown;

    /// <summary>
    /// Fills <paramref name="through"/> with the value of each scope, in scope order (<see cref="Unknown"/> for a
    /// conversation without one). Call it before acquiring the query's reader. Lock-free; one dictionary lookup per scope
    /// (about 0.5 ms for 20,000 scopes).
    /// </summary>
    public void Read(IReadOnlyList<SearchScope> scopes, Span<long> through)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        if (through.Length < scopes.Count)
        {
            throw new ArgumentException("The span is shorter than the scopes.", nameof(through));
        }

        for (int i = 0; i < scopes.Count; i++)
        {
            through[i] = _values.TryGetValue(scopes[i].ConversationId, out long seq) ? seq : Unknown;
        }
    }
}
