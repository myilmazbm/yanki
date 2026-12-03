using Lucene.Net.Index;
using Lucene.Net.Store;
using Yanki.Core.Search;
using Yanki.Search.Analysis;
using Yanki.Search.Index;
using Yanki.Search.Query;

namespace Yanki.Search.Tests;

/// <summary>
/// The two filter forms and the default selection give, page by page through their cursors, exactly the list a
/// plain reference computes without any walk, stop or index (P20 (dz)–(eb)) — on generated data whose doc id order is
/// only close to time order (jitter) and whose batches are applied shuffled (a conversation's rows out of seq order),
/// with edits that re-add old messages at the end, deletions (placeholders), equal times, rows never indexed (the
/// one-document-per-seq invariant broken on purpose in one conversation, kept by seq placeholders in another), published
/// highest seqs below some conversations' last seq, open gaps whose rows the reader already holds (P20 (es): not visible
/// yet), scopes with an unknown, a current and a stale last seq, and segments small enough that the backward windows, the
/// early stop and the counting stop run.
/// </summary>
public sealed class FilterFormEquivalenceTests
{
    private static readonly string[] Words =
    [
        "toplantı", "toplantıda", "toplantılar", "rapor", "raporu", "görüşme", "gorusme", "istanbul", "İstanbul'da",
        "meeting", "meetings", "kitap", "kitabı", "proje", "yarın", "release", "plan", "bütçe",
    ];

    public static TheoryData<string> Selectors => ["term", "conversation", "default", "term+runner", "conversation+runner"];

    [Theory]
    [MemberData(nameof(Selectors))]
    public async Task Every_form_matches_the_reference(string selector)
    {
        FilterForm? forced = selector switch
        {
            "term" or "term+runner" => FilterForm.TermDriven,
            "conversation" or "conversation+runner" => FilterForm.ConversationDriven,
            _ => null,
        };
        QueryPolicy policy = QueryPolicy.Default with { ForcedForm = forced, TypoEnabled = false, MinWindow = LeafTimeInfo.Block, SinglePass = 16 };

        // The other scan beside the forced one from the first window, in turns of a few units, and a deferred count that
        // reads no more than the walk (m3-search-skew): windows end with either scan, partly offered by both.
        if (selector.EndsWith("+runner", StringComparison.Ordinal))
        {
            policy = policy with { RunnerAfter = 0, RunnerChunk = 3, RunnerRatio = 2, CountAhead = 0 };
        }
        await using TestIndex index = await TestIndex.OpenAsync(policy);
        Corpus corpus = await Corpus.BuildAsync(index, seed: 20261201);
        await index.Handle.CommitAsync(new SearchFeedPosition(null, 1), CancellationToken.None);
        using (DirectoryReader reader = DirectoryReader.Open(FSDirectory.Open(index.Path)))
        {
            // The walk must have met segments that take several backward windows, and deleted documents.
            Assert.Contains(reader.Leaves, l => l.AtomicReader.MaxDoc > 2 * LeafTimeInfo.Block);
            Assert.True(reader.NumDeletedDocs > 0);
        }

        foreach ((string Text, SearchScope[] Scopes, Guid[] Senders, DateTime? After, DateTime? Before, int Limit) q in corpus.Queries())
        {
            var query = new SearchIndexQuery(q.Text, q.Scopes, q.Senders, q.After, q.Before, q.Limit, default);
            List<SearchHitRecord> actual = await index.SearchAllAsync(query);
            List<SearchDocument> expected = corpus.Reference(query);
            Assert.Equal(expected.Select(d => d.MessageId), actual.Select(h => h.MessageId));
            Assert.Equal(expected.Select(d => (d.ConversationId, d.Seq, d.SenderId)), actual.Select(h => (h.ConversationId, h.Seq, h.SenderId)));
            Assert.DoesNotContain(actual, h => corpus.Deleted.Contains(h.MessageId));
        }
    }

    private sealed class Corpus
    {
        private readonly Dictionary<Guid, SearchDocument> _live = [];
        private readonly Random _random;
        private readonly Guid[] _conversations;
        private readonly Guid[] _senders;
        private readonly Dictionary<Guid, long> _lastSeq = [];
        private readonly Dictionary<Guid, SearchableSeqs> _published = [];

        private Corpus(int seed)
        {
            _random = new Random(seed);
            _conversations = [.. Enumerable.Range(0, 30).Select(_ => new Guid(Bytes()))];
            _senders = [.. Enumerable.Range(0, 8).Select(_ => new Guid(Bytes()))];
        }

        public DateTime Start { get; } = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>Messages deleted (each has a placeholder in the index).</summary>
        public HashSet<Guid> Deleted { get; } = [];

        public static async Task<Corpus> BuildAsync(TestIndex index, int seed)
        {
            var corpus = new Corpus(seed);
            const int Messages = 12_000;
            long previousTicks = 0;
            var batch = new List<SearchDocument>();
            var deletions = new List<SearchDocument>();
            var seqPlaceholders = new List<SearchDeletion>();
            for (int i = 0; i < Messages; i++)
            {
                Guid conversation = corpus._conversations[corpus._random.Next(corpus._conversations.Length)];
                long seq = corpus._lastSeq[conversation] = corpus._lastSeq.GetValueOrDefault(conversation) + 1;

                // About 37 s apart, shifted by up to ±300 positions (the feed's order is close to time order, not
                // equal); every 50th message shares the previous one's time exactly.
                long ticks = i % 50 == 49 ? previousTicks
                    : corpus.Start.Ticks + ((i + corpus._random.Next(-300, 301)) * 37 * TimeSpan.TicksPerSecond) + corpus._random.Next(1_000);
                previousTicks = ticks;
                var document = new SearchDocument(
                    new Guid(corpus.Bytes()),
                    conversation,
                    seq,
                    corpus._senders[corpus._random.Next(corpus._senders.Length)],
                    new DateTime(Math.Max(ticks, corpus.Start.Ticks), DateTimeKind.Utc),
                    null,
                    corpus.Body());

                // A row the index never gets: in conversation 3 its seq has no document (the invariant broken on purpose,
                // so that scope's count never completes); in conversation 11 a seq placeholder stands in for it, as the
                // repair writes one when SQL has no row (P20 (es)).
                bool lost = (conversation == corpus._conversations[3] || conversation == corpus._conversations[11]) && seq % 97 == 50;
                if (!lost)
                {
                    batch.Add(document);
                    corpus._live[document.MessageId] = document;
                }
                else if (conversation == corpus._conversations[11])
                {
                    seqPlaceholders.Add(IndexFields.SeqPlaceholder(conversation, seq, document.CreatedAt));
                }

                // Edits re-add an older message (original time and seq) at the end of the doc id order; deletions remove one.
                if (corpus._live.Count > 10 && corpus._random.NextDouble() < 0.03)
                {
                    SearchDocument old = corpus.Any();
                    SearchDocument edited = old with { Body = corpus.Body() };
                    batch.Add(edited);
                    corpus._live[old.MessageId] = edited;
                }

                if (corpus._live.Count > 10 && corpus._random.NextDouble() < 0.02)
                {
                    SearchDocument gone = corpus.Any();
                    deletions.Add(gone);
                    corpus.Deleted.Add(gone.MessageId);
                    corpus._live.Remove(gone.MessageId);
                    batch.RemoveAll(d => d.MessageId == gone.MessageId);
                }

                if (batch.Count >= 300 || i == Messages - 1)
                {
                    // Shuffled: a conversation's rows reach the index out of seq order (and out of time order). A message
                    // edited within the batch is applied once, in its latest state.
                    List<SearchDocument> latest = [.. batch.GroupBy(d => d.MessageId).Select(g => g.Last())];
                    corpus._random.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(latest));
                    await index.ApplyAsync(latest, [.. deletions]);
                    await index.Handle.ApplyAsync(new SearchIndexBatch([], [.. seqPlaceholders]), CancellationToken.None);
                    batch.Clear();
                    deletions.Clear();
                    seqPlaceholders.Clear();
                }
            }

            // Published highest seqs below the last seq in some conversations (rows above them are not visible yet), one
            // at 0; in every other one of them open gaps a little below the highest (and one in the visible tail of the
            // thin profile), whose documents the reader already holds: not visible yet, and their seqs count as seen.
            var published = new List<SearchableUpdate>();
            for (int c = 0; c < corpus._conversations.Length; c += 4)
            {
                Guid conversation = corpus._conversations[c];
                long high = c == 8 ? 0 : Math.Max(0, corpus._lastSeq.GetValueOrDefault(conversation) - corpus._random.Next(0, 6));
                long[] gaps = c % 8 == 0 && high > 40 ? [high - 30, high - 28, high - 1, high - 1] : [];
                var value = new SearchableSeqs(high, gaps);
                corpus._published[conversation] = value;
                published.Add(new SearchableUpdate(conversation, value));
            }

            index.Refresh([.. published]);
            return corpus;
        }

        public IEnumerable<(string Text, SearchScope[] Scopes, Guid[] Senders, DateTime? After, DateTime? Before, int Limit)> Queries()
        {
            SearchScope[] all = [.. _conversations.Select(c => new SearchScope(c, 1, _lastSeq.GetValueOrDefault(c)))];
            SearchScope[] few = [.. _conversations.Take(3).Select(c => new SearchScope(c, (_lastSeq.GetValueOrDefault(c) / 2) + 1, _lastSeq.GetValueOrDefault(c)))];
            SearchScope[] unknown = [.. _conversations.Skip(5).Take(12).Select(c => new SearchScope(c, _random.Next(1, 60), 0))];
            SearchScope[] one = [new SearchScope(_conversations[7], 10, 10)];

            // The thin profile (P20 (dz)): every conversation, its last one to three messages visible; and the same with a
            // stale last seq (messages sent after the read), some scopes named twice. One thin scope spans its whole history,
            // which lacks seqs (lost rows): its count never completes.
            SearchScope[] thin = [.. _conversations.Select(c => new SearchScope(c, c == _conversations[3] ? 1 : Math.Max(1, _lastSeq.GetValueOrDefault(c) - _random.Next(0, 3)), _lastSeq.GetValueOrDefault(c)))];
            SearchScope[] stale = [.. _conversations.Select(c => new SearchScope(c, Math.Max(1, _lastSeq.GetValueOrDefault(c) - 9), _lastSeq.GetValueOrDefault(c) - 4)), .. thin.Take(4)];
            DateTime middle = Start.AddDays(10);
            string[] texts = ["toplantı", "rapor yarın", "\"proje toplantı\"", "gorusme", "istanbul meetings", "bütçe", string.Empty];
            foreach (SearchScope[] scopes in new[] { all, few, unknown, one, thin, stale })
            {
                foreach (string text in texts)
                {
                    bool large = scopes == all && text.Length == 0;
                    yield return (text, scopes, [], null, null, 50);
                    if (!large)
                    {
                        yield return (text, scopes, [], null, null, 7);
                    }
                }

                yield return ("kitap", scopes, [_senders[0], _senders[3]], null, null, 7);
                yield return (string.Empty, scopes, [_senders[1]], middle, middle.AddDays(3), 7);
                yield return ("plan", scopes, [], middle, null, 7);
                yield return ("plan", scopes, [], null, middle, 7);
            }
        }

        /// <summary>The expected list: filter every live message, match its tokens, sort by the K9 (a) order.</summary>
        public List<SearchDocument> Reference(SearchIndexQuery query)
        {
            QueryText text = QueryText.Parse(query.Text)!;

            // The visibility rule (P20 (ea), (es)): frontier <= seq <= effective last, the smaller of the request's last seq
            // (0: none) and the published highest seq (when the node has one), outside the published gaps; a conversation
            // named twice keeps the narrower bounds.
            var ranges = new Dictionary<Guid, (long From, long Last)>();
            foreach (SearchScope scope in query.Scopes)
            {
                long last = scope.LastSeq > 0 ? scope.LastSeq : long.MaxValue;
                if (_published.TryGetValue(scope.ConversationId, out SearchableSeqs? published))
                {
                    last = Math.Min(last, published.High);
                }

                ranges[scope.ConversationId] = ranges.TryGetValue(scope.ConversationId, out (long From, long Last) r)
                    ? (Math.Max(r.From, scope.VisibleFromSeq), Math.Min(r.Last, last))
                    : (scope.VisibleFromSeq, last);
            }

            var matches = new List<(SearchDocument Document, int Class)>();
            foreach (SearchDocument document in _live.Values)
            {
                if (!ranges.TryGetValue(document.ConversationId, out (long From, long Last) range) || document.Seq < range.From || document.Seq > range.Last
                    || (_published.TryGetValue(document.ConversationId, out SearchableSeqs? gaps) && gaps.InGap(document.Seq))
                    || (query.SenderIds.Count > 0 && !query.SenderIds.Contains(document.SenderId))
                    || (query.After is DateTime after && document.CreatedAt < after)
                    || (query.Before is DateTime before && document.CreatedAt >= before))
                {
                    continue;
                }

                int matchClass = Class(text, document.Body);
                if (matchClass >= 0)
                {
                    matches.Add((document, matchClass));
                }
            }

            return [.. matches
                .OrderByDescending(m => m.Document.CreatedAt.Ticks / TimeSpan.TicksPerDay)
                .ThenBy(m => m.Class)
                .ThenByDescending(m => m.Document.CreatedAt.Ticks)
                .ThenByDescending(m => IndexFields.Split(m.Document.MessageId).High)
                .ThenByDescending(m => IndexFields.Split(m.Document.MessageId).Low)
                .Select(m => m.Document)];
        }

        private static int Class(QueryText text, string body)
        {
            if (text.MatchesNothing)
            {
                return -1;
            }

            string[] exact = [.. TextAnalysis.Tokens(body).Select(t => t.Text)];
            string[] stems = [.. exact.Select(TextStemmer.Stem)];
            int result = 0;
            foreach (QueryClause clause in text.Clauses)
            {
                int c = Contains(exact, [.. clause.Tokens.Select(t => t.Exact)]) ? 0
                    : Contains(stems, [.. clause.Tokens.Select(t => t.Stem)]) ? 1
                    : -1;
                if (c < 0)
                {
                    return -1;
                }

                result = Math.Max(result, c);
            }

            return result;
        }

        private static bool Contains(string[] tokens, string[] sequence)
        {
            for (int i = 0; i + sequence.Length <= tokens.Length; i++)
            {
                if (sequence.Select((s, j) => tokens[i + j] == s).All(x => x))
                {
                    return true;
                }
            }

            return false;
        }

        private SearchDocument Any() => _live.Values.ElementAt(_random.Next(_live.Count));

        private string Body() => string.Join(' ', Enumerable.Range(0, _random.Next(1, 7)).Select(_ => Words[_random.Next(Words.Length)]));

        private byte[] Bytes()
        {
            byte[] bytes = new byte[16];
            _random.NextBytes(bytes);
            return bytes;
        }
    }
}
