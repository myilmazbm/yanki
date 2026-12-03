using Lucene.Net.Index;
using Lucene.Net.Store;
using Xunit.Abstractions;
using Yanki.Core.Search;
using Yanki.Search.Index;
using Yanki.Search.Query;
using Yanki.Search.Tests.Legacy;

namespace Yanki.Search.Tests;

/// <summary>
/// The walk m3-search-speed wrote (requirements read as a leapfrog conjunction, the conversation form's window-by-window
/// collection, the sender's postings) returns exactly what the walk before it returned (<see cref="LegacyQueryWalk"/>),
/// page by page through the cursor, in both filter forms, strict and typo-tolerant: random queries of one to four
/// clauses with stems, typo alternatives, phrases and quoted words, <c>in</c>, <c>from</c> with one or two senders,
/// <c>after</c> and <c>before</c>, scopes with frontiers, unknown and stale last seqs, and the node's open gaps, on a
/// seeded corpus whose doc id order is only close to time order, with edits, deletions, seq placeholders, lost rows and
/// segments small enough for the backward windows and both stops. Two vocabularies that never share a message make
/// conjunctions of common words that match nothing (the leapfrog's worst case).
/// </summary>
public sealed class EvaluationEquivalenceTests(ITestOutputHelper output)
{
    private static readonly string[] Turkish =
    [
        "toplantı", "toplantıda", "toplantılar", "rapor", "raporu", "raporlar", "görüşme", "gorusme", "istanbul", "İstanbul'da",
        "kitap", "kitabı", "proje", "projede", "yarın", "bütçe", "bütçede", "daha", "bir", "tamam", "gibi", "sonra", "olarak",
        "rapr", "projee", "toplanti", "dahaa",
    ];

    private static readonly string[] English = ["meeting", "meetings", "release", "plan", "the", "and", "report", "budget", "meetng", "relase"];

    [Fact]
    public async Task The_new_walk_returns_what_the_old_one_did()
    {
        // Small windows and an early start of the side-by-side segments, so both run on this corpus.
        var policy = QueryPolicy.Default with { MinWindow = LeafTimeInfo.Block, SinglePass = 16, Parallelism = 3, ParallelAfter = 200 };

        // m3-search-skew: the other form's scan beside the chosen one from the first window (on the side-by-side threads
        // too), in turns of a few units, and a deferred count that reads no more than the walk.
        QueryPolicy runner = policy with { RunnerAfter = 0, RunnerChunk = 3, RunnerRatio = 2, CountAhead = 0 };
        await using TestIndex index = await TestIndex.OpenAsync(policy);
        Corpus corpus = await Corpus.BuildAsync(index, seed: 20261202);
        await index.Handle.CommitAsync(new SearchFeedPosition(null, 1), CancellationToken.None);
        using DirectoryReader reader = DirectoryReader.Open(FSDirectory.Open(index.Path));
        Assert.Contains(reader.Leaves, l => l.AtomicReader.MaxDoc > 4 * LeafTimeInfo.Block);
        Assert.True(reader.NumDeletedDocs > 0);
        Assert.True(reader.Leaves.Count > 3);

        var random = new Random(7);
        int pages = 0;
        int nonEmpty = 0;
        int typoLists = 0;
        int seededPages = 0;
        for (int n = 0; n < 400; n++)
        {
            SearchIndexQuery query = corpus.Query(random);
            var searchable = new SearchableSeqs?[query.Scopes.Count];
            ((LuceneSearchIndexHandle)index.Handle).Searchable.Read(query.Scopes, searchable);
            Assert.Equal(SearchIndexStatus.Ok, CompiledQuery.TryCompile(query, searchable, out CompiledQuery? strict));
            var frequencies = new Dictionary<string, long>(StringComparer.Ordinal);
            IReadOnlyList<string>[] alternatives = TypoExpansion.Expand(reader, strict!, policy, new QueryWork(CancellationToken.None), frequencies);
            bool hasTypo = alternatives.Any(a => a.Count > 0);
            typoLists += hasTypo ? 1 : 0;
            foreach (bool typo in hasTypo ? new[] { false, true } : [false])
            {
                foreach (FilterForm form in new[] { FilterForm.TermDriven, FilterForm.ConversationDriven })
                {
                    SearchIndexQuery page = query;
                    for (int p = 0; p < 6; p++)
                    {
                        Assert.Equal(SearchIndexStatus.Ok, CompiledQuery.TryCompile(page, searchable, out CompiledQuery? compiled));
                        if (typo)
                        {
                            compiled = compiled!.WithTypo(alternatives, frequencies);
                        }

                        IReadOnlyList<Collected> expected = LegacyQueryWalk.Run(reader, compiled!, form, policy, new QueryWork(CancellationToken.None));
                        IReadOnlyList<Collected> actual = QueryWalk.Run(reader, compiled!, form, policy, new QueryWork(CancellationToken.None));
                        IReadOnlyList<Collected> raced = QueryWalk.Run(reader, compiled!, form, runner, new QueryWork(CancellationToken.None));
                        pages++;
                        nonEmpty += expected.Count > 0 ? 1 : 0;
                        Assert.True(
                            expected.SequenceEqual(actual) && expected.SequenceEqual(raced),
                            $"query {n} '{query.Text}' ({query.Scopes.Count} scopes, {query.SenderIds.Count} senders, after {query.After}, before {query.Before}, limit {query.Limit}), {form}, typo {typo}, page {p}: " +
                            $"expected {expected.Count} [{string.Join(", ", expected.Take(3))}], got {actual.Count} [{string.Join(", ", actual.Take(3))}], with the runner {raced.Count} [{string.Join(", ", raced.Take(3))}]");

                        // The first page of a typo-tolerant list as the node asks it: after a strict walk that found
                        // fewer than a page, starting from its results.
                        if (typo && p == 0)
                        {
                            Assert.Equal(SearchIndexStatus.Ok, CompiledQuery.TryCompile(query, searchable, out CompiledQuery? first));
                            IReadOnlyList<Collected> strictHits = QueryWalk.Run(reader, first!, form, policy, new QueryWork(CancellationToken.None));
                            if (strictHits.Count < query.Limit)
                            {
                                IReadOnlyList<Collected> seeded = QueryWalk.Run(reader, compiled!, form, policy, new QueryWork(CancellationToken.None), strictHits);
                                IReadOnlyList<Collected> seededRaced = QueryWalk.Run(reader, compiled!, form, runner, new QueryWork(CancellationToken.None), strictHits);
                                seededPages++;
                                Assert.True(
                                    expected.SequenceEqual(seeded) && expected.SequenceEqual(seededRaced),
                                    $"query {n} '{query.Text}', {form}, typo list from {strictHits.Count} strict results: expected {expected.Count}, got {seeded.Count}");
                            }
                        }

                        if (expected.Count <= query.Limit)
                        {
                            break;
                        }

                        page = query with { Cursor = new SearchCursor(expected[query.Limit - 1].Key, typo).Encode(query) };
                    }
                }
            }
        }

        output.WriteLine($"{pages} pages compared, {nonEmpty} with results; {typoLists} of 400 queries have typo alternatives, {seededPages} typo first pages from known strict results");
        Assert.True(nonEmpty > pages / 3, $"only {nonEmpty} of {pages} pages had results");
        Assert.True(typoLists > 40, $"only {typoLists} queries had typo alternatives");
        Assert.True(seededPages > 20, $"only {seededPages} typo first pages started from known strict results");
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
            _conversations = [.. Enumerable.Range(0, 24).Select(_ => new Guid(Bytes()))];
            _senders = [.. Enumerable.Range(0, 6).Select(_ => new Guid(Bytes()))];
        }

        private DateTime Start { get; } = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);

        public static async Task<Corpus> BuildAsync(TestIndex index, int seed)
        {
            var corpus = new Corpus(seed);
            const int Messages = 14_000;
            var batch = new List<SearchDocument>();
            var deletions = new List<SearchDocument>();
            var seqPlaceholders = new List<SearchDeletion>();
            long previousTicks = 0;
            for (int i = 0; i < Messages; i++)
            {
                // Conversation 0 is busy (a fifth of the messages): the conversation form meets a scope with many
                // postings in one segment.
                Guid conversation = corpus._random.Next(5) == 0 ? corpus._conversations[0] : corpus._conversations[corpus._random.Next(corpus._conversations.Length)];
                long seq = corpus._lastSeq[conversation] = corpus._lastSeq.GetValueOrDefault(conversation) + 1;
                long ticks = i % 40 == 39 ? previousTicks
                    : corpus.Start.Ticks + ((i + corpus._random.Next(-200, 201)) * 29 * TimeSpan.TicksPerSecond) + corpus._random.Next(1_000);
                previousTicks = ticks;
                var document = new SearchDocument(
                    new Guid(corpus.Bytes()),
                    conversation,
                    seq,
                    corpus._senders[corpus._random.Next(corpus._senders.Length)],
                    new DateTime(Math.Max(ticks, corpus.Start.Ticks), DateTimeKind.Utc),
                    null,
                    corpus.Body());

                // Lost rows: in conversation 3 the seq has no document (its count never completes); in conversation 9 a
                // seq placeholder stands in for it.
                bool lost = (conversation == corpus._conversations[3] || conversation == corpus._conversations[9]) && seq % 89 == 40;
                if (!lost)
                {
                    batch.Add(document);
                    corpus._live[document.MessageId] = document;
                }
                else if (conversation == corpus._conversations[9])
                {
                    seqPlaceholders.Add(IndexFields.SeqPlaceholder(conversation, seq, document.CreatedAt));
                }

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

                if (batch.Count >= 350 || i == Messages - 1)
                {
                    List<SearchDocument> latest = [.. batch.GroupBy(d => d.MessageId).Select(g => g.Last())];
                    corpus._random.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(latest));
                    await index.ApplyAsync(latest, [.. deletions]);
                    await index.Handle.ApplyAsync(new SearchIndexBatch([], [.. seqPlaceholders]), CancellationToken.None);
                    batch.Clear();
                    deletions.Clear();
                    seqPlaceholders.Clear();
                }
            }

            // Published highest seqs below the last seq in some conversations, one at 0, and open gaps under some of them.
            var published = new List<SearchableUpdate>();
            for (int c = 0; c < corpus._conversations.Length; c += 3)
            {
                Guid conversation = corpus._conversations[c];
                long high = c == 6 ? 0 : Math.Max(0, corpus._lastSeq.GetValueOrDefault(conversation) - corpus._random.Next(0, 6));
                long[] gaps = c % 6 == 0 && high > 40 ? [high - 30, high - 27, high - 1, high - 1] : [];
                published.Add(new SearchableUpdate(conversation, new SearchableSeqs(high, gaps)));
            }

            index.Refresh([.. published]);
            return corpus;
        }

        public SearchIndexQuery Query(Random random)
        {
            SearchScope[] scopes = random.Next(6) switch
            {
                0 => [.. _conversations.Select(c => new SearchScope(c, 1, Last(c)))],
                1 => [.. _conversations.Take(4).Select(c => new SearchScope(c, (Last(c) / 2) + 1, Last(c)))],
                2 => [new SearchScope(_conversations[random.Next(_conversations.Length)], 1, 0)],
                3 => [.. _conversations.Select(c => new SearchScope(c, c == _conversations[3] ? 1 : Math.Max(1, Last(c) - random.Next(0, 40)), Last(c)))],
                4 => [.. _conversations.Skip(5).Take(10).Select(c => new SearchScope(c, random.Next(1, 60), random.Next(2) == 0 ? 0 : Last(c) - random.Next(0, 5)))],
                _ => [.. _conversations.Where((_, i) => random.Next(3) == 0).Select(c => new SearchScope(c, 1, Last(c))), new SearchScope(_conversations[0], 1, Last(_conversations[0]))],
            };

            string text = random.Next(10) == 0 ? string.Empty : Text(random);
            Guid[] senders = random.Next(4) switch
            {
                0 => [_senders[random.Next(_senders.Length)]],
                1 => [_senders[random.Next(_senders.Length)], _senders[random.Next(_senders.Length)]],
                _ => [],
            };
            DateTime? after = random.Next(5) == 0 ? Start.AddDays(random.Next(0, 4)) : null;
            DateTime? before = random.Next(5) == 0 ? Start.AddDays(random.Next(1, 5)) : null;
            return new SearchIndexQuery(text, scopes, senders, after, before, random.Next(1, 5) * 5, default);
        }

        private static string Text(Random random)
        {
            string[] words = random.Next(4) == 0 ? English : Turkish;
            int clauses = random.Next(1, 5);
            var parts = new List<string>();
            for (int i = 0; i < clauses; i++)
            {
                // Now and then a word of the other vocabulary: a conjunction nothing satisfies.
                string[] from = random.Next(8) == 0 ? (words == English ? Turkish : English) : words;
                string word = from[random.Next(from.Length)];
                parts.Add(random.Next(8) switch
                {
                    0 => $"\"{word} {from[random.Next(from.Length)]}\"",
                    1 => $"\"{word}\"",
                    _ => word,
                });
            }

            return string.Join(' ', parts);
        }

        private long Last(Guid conversation) => _lastSeq.GetValueOrDefault(conversation);

        private SearchDocument Any() => _live.Values.ElementAt(_random.Next(_live.Count));

        private string Body()
        {
            string[] words = _random.Next(5) == 0 ? English : Turkish;
            return string.Join(' ', Enumerable.Range(0, _random.Next(1, 9)).Select(_ => words[_random.Next(words.Length)]));
        }

        private byte[] Bytes()
        {
            byte[] bytes = new byte[16];
            _random.NextBytes(bytes);
            return bytes;
        }
    }
}
