using Lucene.Net.Index;
using Lucene.Net.Util;
using Yanki.Core.Search;
using Yanki.Search.Index;

namespace Yanki.Search.Query;

/// <summary>
/// The authorization filter of one query (T10): the caller's conversations with their visibility frontiers, built
/// from the request's scopes and nothing else. <see cref="Allows"/> is the one check every hit passes, whichever filter
/// form found it (docs/m3-plan.md P18 (f)): the forms decide only which documents are looked at, never which are
/// accepted. The conversation key is the id's two exact halves (no hash of it), so no other conversation can collide.
/// </summary>
internal sealed class ScopeFilter
{
    private readonly Dictionary<(long, long), long> _frontiers;
    private BytesRef[]? _sortedTerms;
    private (long High, long Low)[]? _sortedKeys;

    private ScopeFilter(Dictionary<(long, long), long> frontiers, long visibleDocuments)
    {
        _frontiers = frontiers;
        VisibleDocuments = visibleDocuments;
    }

    /// <summary>
    /// The conversations' index terms, ascending (the merge walk over a segment's conversation terms). Built on first
    /// use: only the filter-driven and conversation-driven forms read it. A filter serves one query on one thread.
    /// </summary>
    public BytesRef[] SortedTerms
    {
        get
        {
            Sort();
            return _sortedTerms!;
        }
    }

    /// <summary>The conversations' keys in the order of <see cref="SortedTerms"/>.</summary>
    public (long High, long Low)[] SortedKeys
    {
        get
        {
            Sort();
            return _sortedKeys!;
        }
    }

    /// <summary>The number of conversations.</summary>
    public int Count => _frontiers.Count;

    /// <summary>
    /// Σ (<c>LastSeq − VisibleFromSeq + 1</c>) over the scopes: what the caller can see at most (P18 (f)); −1 when a
    /// scope's <c>LastSeq</c> is unknown (0). Only the form selection reads it; it never narrows or widens the filter.
    /// </summary>
    public long VisibleDocuments { get; }

    /// <summary>Builds the filter. A conversation named twice keeps its larger (narrower) frontier.</summary>
    public static ScopeFilter Create(IReadOnlyList<SearchScope> scopes)
    {
        var frontiers = new Dictionary<(long, long), long>(scopes.Count);
        long visible = 0;
        foreach (SearchScope scope in scopes)
        {
            (long, long) key = IndexFields.Split(scope.ConversationId);
            frontiers[key] = frontiers.TryGetValue(key, out long existing) ? Math.Max(existing, scope.VisibleFromSeq) : scope.VisibleFromSeq;
            if (visible >= 0)
            {
                visible = scope.LastSeq <= 0 ? -1 : visible + Math.Max(0, scope.LastSeq - Math.Max(1, scope.VisibleFromSeq) + 1);
            }
        }

        return new ScopeFilter(frontiers, visible);
    }

    private void Sort()
    {
        if (_sortedTerms is not null)
        {
            return;
        }

        var ordered = _frontiers.Keys.Select(key => (Term: IndexFields.ConversationTerm(IndexFields.Join(key.Item1, key.Item2)), Key: key)).ToArray();
        Array.Sort(ordered, static (a, b) => a.Term.CompareTo(b.Term));
        _sortedKeys = [.. ordered.Select(o => o.Key)];
        _sortedTerms = [.. ordered.Select(o => o.Term)];
    }

    /// <summary>The access check: the conversation is a scope and <paramref name="seq"/> is at or above its frontier.</summary>
    public bool Allows(long conversationHigh, long conversationLow, long seq) =>
        _frontiers.TryGetValue((conversationHigh, conversationLow), out long frontier) && seq >= frontier;

    /// <summary>The frontier of a conversation of the filter.</summary>
    public long FrontierOf((long High, long Low) key) => _frontiers[key];

    /// <summary>
    /// Calls <paramref name="visit"/> with each scope's postings in <paramref name="leaf"/> (live documents only),
    /// walking the segment's conversation terms and the sorted scopes together: a seek per scope at most, fewer when
    /// the segment holds few conversations.
    /// </summary>
    public void ForEachConversation(AtomicReader leaf, Action<int, DocsEnum> visit)
    {
        Terms? terms = leaf.GetTerms(IndexFields.Conversation);
        if (terms is null || _frontiers.Count == 0)
        {
            return;
        }

        BytesRef[] sorted = SortedTerms;
        TermsEnum termsEnum = terms.GetEnumerator();
        DocsEnum? reuse = null;
        int i = 0;
        while (i < sorted.Length)
        {
            TermsEnum.SeekStatus status = termsEnum.SeekCeil(sorted[i]);
            if (status == TermsEnum.SeekStatus.END)
            {
                return;
            }

            if (status == TermsEnum.SeekStatus.FOUND)
            {
                reuse = termsEnum.Docs(leaf.LiveDocs, reuse, DocsFlags.NONE);
                visit(i, reuse);
                i++;
                continue;
            }

            // The segment's next conversation term is past scope i: jump to the first scope at or after it.
            BytesRef next = termsEnum.Term;
            int lo = i + 1;
            int hi = sorted.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) >>> 1;
                if (sorted[mid].CompareTo(next) < 0)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            i = lo;
        }
    }
}
