using Lucene.Net.Index;
using Lucene.Net.Store;
using Yanki.Core.Search;
using Yanki.Search.Analysis;
using Yanki.Search.Index;
using Yanki.Search.Query;

namespace Yanki.Search.Tests;

/// <summary>
/// The three filter forms and the default selection give, page by page through their cursors, exactly the list a
/// plain reference computes without any walk, stop or index (P18 (f)) — on generated data whose doc id order is only
/// close to time order (jitter), with edits that re-add old messages at the end, deletions, equal times, and segments
/// small enough that the backward windows and the early stop run.
/// </summary>
public sealed class FilterFormEquivalenceTests
{
    private static readonly string[] Words =
    [
        "toplantı", "toplantıda", "toplantılar", "rapor", "raporu", "görüşme", "gorusme", "istanbul", "İstanbul'da",
        "meeting", "meetings", "kitap", "kitabı", "proje", "yarın", "release", "plan", "bütçe",
    ];

    public static TheoryData<string> Selectors => ["term", "filter", "conversation", "default"];

    [Theory]
    [MemberData(nameof(Selectors))]
    public async Task Every_form_matches_the_reference(string selector)
    {
        IFilterFormSelector chosen = selector switch
        {
            "term" => new FixedFilterFormSelector(FilterForm.TermDriven),
            "filter" => new FixedFilterFormSelector(FilterForm.FilterDriven),
            "conversation" => new FixedFilterFormSelector(FilterForm.ConversationDriven),
            _ => new CostFilterFormSelector(),
        };
        QueryPolicy policy = QueryPolicy.Default with { Selector = chosen, TypoEnabled = false, MinWindow = LeafTimeInfo.Block, SinglePass = 16 };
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
        }
    }

    private sealed class Corpus
    {
        private readonly Dictionary<Guid, SearchDocument> _live = [];
        private readonly Random _random;
        private readonly Guid[] _conversations;
        private readonly Guid[] _senders;
        private readonly Dictionary<Guid, long> _lastSeq = [];

        private Corpus(int seed)
        {
            _random = new Random(seed);
            _conversations = [.. Enumerable.Range(0, 30).Select(_ => new Guid(Bytes()))];
            _senders = [.. Enumerable.Range(0, 8).Select(_ => new Guid(Bytes()))];
        }

        public DateTime Start { get; } = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);

        public static async Task<Corpus> BuildAsync(TestIndex index, int seed)
        {
            var corpus = new Corpus(seed);
            const int Messages = 12_000;
            long previousTicks = 0;
            var batch = new List<SearchDocument>();
            var deletions = new List<SearchDocument>();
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
                batch.Add(document);
                corpus._live[document.MessageId] = document;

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
                    corpus._live.Remove(gone.MessageId);
                    batch.RemoveAll(d => d.MessageId == gone.MessageId);
                }

                if (batch.Count >= 300 || i == Messages - 1)
                {
                    await index.ApplyAsync([.. batch], [.. deletions]);
                    batch.Clear();
                    deletions.Clear();
                }
            }

            return corpus;
        }

        public IEnumerable<(string Text, SearchScope[] Scopes, Guid[] Senders, DateTime? After, DateTime? Before, int Limit)> Queries()
        {
            SearchScope[] all = [.. _conversations.Select(c => new SearchScope(c, 1, _lastSeq.GetValueOrDefault(c)))];
            SearchScope[] few = [.. _conversations.Take(3).Select(c => new SearchScope(c, (_lastSeq.GetValueOrDefault(c) / 2) + 1, _lastSeq.GetValueOrDefault(c)))];
            SearchScope[] unknown = [.. _conversations.Skip(5).Take(12).Select(c => new SearchScope(c, _random.Next(1, 60), 0))];
            SearchScope[] one = [new SearchScope(_conversations[7], 10, 10)];
            DateTime middle = Start.AddDays(10);
            string[] texts = ["toplantı", "rapor yarın", "\"proje toplantı\"", "gorusme", "istanbul meetings", "bütçe", string.Empty];
            foreach (SearchScope[] scopes in new[] { all, few, unknown, one })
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
            var frontiers = query.Scopes.ToDictionary(s => s.ConversationId, s => s.VisibleFromSeq);
            var matches = new List<(SearchDocument Document, int Class)>();
            foreach (SearchDocument document in _live.Values)
            {
                if (!frontiers.TryGetValue(document.ConversationId, out long frontier) || document.Seq < frontier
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
