using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Util;
using Yanki.Search.Index;

namespace Yanki.Search.Query;

/// <summary>
/// The newest-first walk (docs/m3-measurements.md §1.7, §1.10, §2.9 item 1; P18 (e)): segments by their newest time,
/// each read from its end backwards in doubling windows, stopping as soon as the collected k-th result is better than
/// anything not yet read could be (<see cref="LeafTimeInfo"/>, <see cref="ResultKey.BestAt"/>). The stop is exact for
/// any doc id order; how early it comes depends on how close the order is to time order. The walk also stops by
/// counting (<see cref="ScopeCounter"/>, P20 (dz)) once every visible document of every scope has been read. Provisional
/// by design (P18 (g)): the window sizes and the single-pass threshold sit in <see cref="QueryPolicy"/>, the form choice
/// in <see cref="FormSelection"/>.
/// </summary>
/// <remarks>
/// <para><b>Which documents are looked at</b> (m3-search-speed). A document is offered to the scan's checks only when it
/// satisfies the query's <see cref="Requirements"/>: it holds every clause's stem (or a typo alternative, or for a quoted
/// word its exact form) and, with <c>from</c>, one of the senders. A window is read in one of two ways: the term scan
/// (<see cref="TermScan"/>) reads the documents of the requirements as a leapfrog <see cref="Conjunction"/> led by the
/// rarest one; the scope scan (<see cref="ScopeScan"/>) reads the window's visible documents of the scopes (counting them)
/// and keeps those the conjunction holds. Every result satisfies every requirement, and every offered document passes the
/// same checks (the scopes and the visibility rule, the placeholder, the time and sender filters, the clause matcher, the
/// cursor), so the set a window offers is a superset of its results and the collected top is the same whichever scan
/// read the window, and the same when both offered some of its documents (<see cref="TopResults.Offer"/> takes a
/// document once).</para>
/// <para><b>The two forms</b> (P20 (eb)). The form the rule chose (<see cref="FormSelection"/>) reads every window with
/// its scan: the term form with the term scan, the conversation form with the scope scan. The rule estimates both forms
/// as if the matches were spread evenly over the visible documents; when they are not (a member of a channel whose
/// millions of messages match nothing, m3-search-skew) the chosen scan can read far more than the estimate.
/// Two things bound what such a page costs.</para>
/// <para><b>1. Segments where nothing can match.</b> A segment in which some requirement has no document, or whose
/// documents are all newer than anything that may still be a result, is not read at all. The lead requirement is looked up
/// in every segment (the term scan opens it anyway); the others only where the scope scan leads and the segment's scope
/// documents are more than a single pass (<see cref="SegmentRequirements.AnyEmpty"/>), since an empty follower costs the
/// term scan one lead posting a window. Its scope documents are not needed for the results, only for the count; the segment is put
/// on the deferred count (<see cref="DeferredCount"/>), which reads it only within an allowance:
/// <see cref="QueryPolicy.CountAhead"/> units, then as many units as the walk itself has done. The count is exact
/// whatever order the segments are counted in (a bit per seq), so it completes only once every visible seq has been seen
/// in a segment or window that the walk has finished offering; a scope that never completes is read to the end of every
/// later segment, as before.</para>
/// <para><b>2. The other scan beside the chosen one.</b> Once the walk has done S units, S twice its chosen form's estimate
/// E, or the other form's estimate when that is more, but at most 4 E, and at least <see cref="QueryPolicy.RunnerAfter"/>
/// units, every window is read by both scans in turns, the chosen
/// one <see cref="QueryPolicy.RunnerRatio"/> × <see cref="QueryPolicy.RunnerChunk"/> units, then the other one
/// <see cref="QueryPolicy.RunnerChunk"/> units, until one of them has read the whole window; that one's offers cover the
/// window, the other's partial offers are a subset. A window that the scope scan did not finish is put on the deferred
/// count. When the other scan finishes first, it leads the next windows (it gets the long turns) until the one beside it
/// finishes a window first: the walk changes form where the text and the scopes disagree with the estimate. With A and B
/// the work each scan needs for a window alone, the window costs at most (r + 1) (min(A, B) + c), r the ratio and c the
/// chunk, and (1 + 1/r) min(A, B) + c when the leading scan is the cheaper one.</para>
/// <para><b>The bound</b> (r = 4). The walk reads the same windows as either form would until it stops: by time (the same
/// stop in every form), at the end, or by the count. The count of the conversation form completes at the same point or,
/// when part of it was deferred, after the walk has done at most as much work again as the deferred part (which the
/// conversation form had read itself). So a page costs at most twice the walk (the count's allowance) and the walk at
/// most (r + 1) times the cheaper scan per window once the other scan runs: about 2 (r + 1) = 10 times the term form's
/// work and 4 (r + 1) = 20 times the conversation form's, plus the start S (at most max(4 E, RunnerAfter)),
/// <see cref="QueryPolicy.CountAhead"/>, a chunk per window and turn and a single pass of at most
/// <see cref="QueryPolicy.SinglePass"/> scope documents per segment. S is the one term that is not a fixed floor: it is
/// bounded by the rule's estimate of the chosen form, not by what the cheaper form actually costs, so a page whose chosen
/// form costs far more than its estimate while the other costs far less (the term form chosen, the matches all in the
/// caller's own newest conversations, the lead's newest postings in conversations the caller cannot see) pays up to 4 E
/// before it switches. When the rule chose right, the other scan never starts and the deferred count reads at most the
/// allowance.</para>
/// <para><b>Windows.</b> The scope scan collects a window's scope postings when it reads the window, not the whole
/// segment first, so a page that fills in the newest window of a segment stops there however many visible documents the
/// segment holds.</para>
/// <para><b>Side by side.</b> A term-form walk that has done <see cref="QueryPolicy.ParallelAfter"/> units of work without
/// stopping is reading most of the index (rare matches, or a conjunction that matches nothing, which only reading every
/// lead posting can prove); it reads its next segments in batches of <see cref="QueryPolicy.Parallelism"/> on several
/// threads (<see cref="WalkSideBySide"/>), each window with the same turns of the two scans; those segments are not
/// counted. The conversation form stays on one thread (its count is shared).</para>
/// </remarks>
internal sealed class QueryWalk : IDisposable
{
    private readonly IndexReader _reader;
    private readonly CompiledQuery _query;
    private readonly FilterForm _form;
    private readonly QueryPolicy _policy;
    private readonly QueryWork _work;
    private readonly TopResults _top;
    private readonly ResultKey? _cursor;
    private readonly long _upper;
    private readonly Requirements _requirements;
    private readonly Requirements[]? _alternatives;
    private readonly long _runnerAfter;
    private readonly DeferredCount _deferred;
    private ScopeCounter? _counter;
    private bool _runner;
    private bool _scopeLeads;
    private long _countUnits;
    private long _countFrom;

    private QueryWalk(IndexReader reader, CompiledQuery query, FilterForm form, QueryPolicy policy, QueryWork work, IReadOnlyList<Collected>? strict, Requirements? requirements, double estimateMicros, double otherMicros)
    {
        _reader = reader;
        _query = query;
        _form = form;
        _policy = policy;
        _work = work;
        _top = new TopResults(query.Limit + 1);
        _cursor = query.Cursor?.After;
        _upper = query.UpperTicks;
        _requirements = requirements ?? Requirements.Of(query);
        _ = _requirements.LeadCount(reader); // orders them rarest first
        _runnerAfter = RunnerStart(policy, estimateMicros, otherMicros);
        _deferred = new DeferredCount(policy);
        if (strict is not null)
        {
            if (!query.Typo || query.Cursor is not null || strict.Count > query.Limit)
            {
                throw new ArgumentException("Known strict results seed only the first page of a typo-tolerant list, from a strict walk that ran to the end.", nameof(strict));
            }

            _alternatives = Requirements.AlternativesOnly(query);
            foreach (Requirements alternative in _alternatives)
            {
                _ = alternative.LeadCount(reader);
            }

            foreach (Collected known in strict)
            {
                _top.Offer(known);
            }
        }
    }

    /// <summary>
    /// Runs the walk and returns up to <c>Limit + 1</c> results in order (one more than a page: whether a next page
    /// exists). Its work is added to <paramref name="work"/>, which also carries the cancellation.
    /// </summary>
    /// <param name="reader">The reader.</param>
    /// <param name="query">The query.</param>
    /// <param name="form">The filter form.</param>
    /// <param name="policy">The windows.</param>
    /// <param name="work">The work counters and the cancellation.</param>
    /// <param name="strict">
    /// For the first page of a typo-tolerant list (K9: asked only when the strict list had fewer results than a page):
    /// the strict walk's results on the same reader, which are then all its results, since a walk that collects fewer
    /// than a page never stops early. They are the list's results of the exact and stemmed classes (a document whose
    /// every clause matches exactly or by stem gets the same class in both lists), so the walk only looks for the
    /// others, the documents matching some clause only by a typo alternative: the term scan reads, per clause with
    /// alternatives, the conjunction led by those alternatives instead of the clause's stem.
    /// </param>
    /// <param name="requirements">The query's requirements when the caller has made and ordered them already (the form selection reads their counts).</param>
    /// <param name="estimateMicros">The rule's estimate for <paramref name="form"/> (µs, <see cref="FormChoice"/>).</param>
    /// <param name="otherMicros">
    /// The rule's estimate for the other form. The other scan starts once the walk has done twice
    /// <paramref name="estimateMicros"/>, or <paramref name="otherMicros"/> when that is more (before the chosen form has
    /// cost what the other one was expected to cost in all, switching is not expected to pay), but at most four times
    /// <paramref name="estimateMicros"/>, in work units, and at least <see cref="QueryPolicy.RunnerAfter"/> units. 0 and 0:
    /// at that floor.
    /// </param>
    public static IReadOnlyList<Collected> Run(IndexReader reader, CompiledQuery query, FilterForm form, QueryPolicy policy, QueryWork work, IReadOnlyList<Collected>? strict = null, Requirements? requirements = null, double estimateMicros = 0, double otherMicros = 0)
    {
        using var walk = new QueryWalk(reader, query, form, policy, work, strict, requirements, estimateMicros, otherMicros);
        walk.Execute();
        return walk._top.Items;
    }

    /// <summary>
    /// The rule's choice and the walk, as the search handle runs them (P20 (eb)): the requirements, the query's shape, the
    /// form (<see cref="FormSelection.Choose"/>, or the policy's forced form) and the walk with both estimates, which set
    /// when the other scan starts.
    /// </summary>
    /// <param name="reader">The reader.</param>
    /// <param name="query">The query.</param>
    /// <param name="policy">The policy.</param>
    /// <param name="work">The work counters and the cancellation.</param>
    /// <param name="strict">As for <see cref="Run"/>.</param>
    public static (IReadOnlyList<Collected> Hits, FormChoice Choice) RunChosen(IndexReader reader, CompiledQuery query, QueryPolicy policy, QueryWork work, IReadOnlyList<Collected>? strict = null)
    {
        Requirements requirements = Requirements.Of(query);
        Requirements[] alternatives = strict is null ? [] : Requirements.AlternativesOnly(query);
        long driving = strict is null ? requirements.LeadCount(reader) : alternatives.Sum(r => r.LeadCount(reader));
        double joint = strict is null ? requirements.Joint(reader) : Math.Min(1, alternatives.Sum(r => r.Joint(reader)));
        int segments = reader.Leaves.Count;
        var shape = new QueryShape(reader.NumDocs, driving, joint, query.Scopes.VisibleDocuments, query.Scopes.Spread(segments), query.Scopes.Count, segments, query.Limit + 1, policy.Parallelism, policy.ParallelAfter);
        FormChoice choice = FormSelection.Choose(shape, policy.ForcedForm);
        bool term = choice.Form == FilterForm.TermDriven;
        IReadOnlyList<Collected> hits = Run(reader, query, choice.Form, policy, work, strict, requirements, term ? choice.TermCost : choice.ConversationCost, term ? choice.ConversationCost : choice.TermCost);
        return (hits, choice);
    }

    /// <summary>Returns the count's pooled bits.</summary>
    public void Dispose() => _counter?.Dispose();

    /// <summary>
    /// The walk units after which the other scan runs: twice the chosen form's estimate, or the other form's estimate when
    /// that is more, but never more than four times the chosen form's estimate (the other estimate rests on the same
    /// independence and can be wrong without limit); at least the policy's floor (an infinite estimate: never).
    /// </summary>
    private static long RunnerStart(QueryPolicy policy, double estimateMicros, double otherMicros)
    {
        if (policy.RunnerAfter == long.MaxValue)
        {
            return long.MaxValue;
        }

        double chosen = FormSelection.Units(estimateMicros);
        double units = Math.Min(Math.Max(2 * chosen, FormSelection.Units(otherMicros)), 4 * chosen);
        return !(units > policy.RunnerAfter) ? policy.RunnerAfter : units >= long.MaxValue / 2 ? long.MaxValue / 2 : (long)units;
    }

    /// <summary>Saturating addition of two non-negative amounts.</summary>
    private static long Add(long a, long b) => a > long.MaxValue - b ? long.MaxValue : a + b;

    /// <summary>The work of the walk itself: everything but the deferred count.</summary>
    private long WalkUnits => _work.Units - _countUnits;

    private void Execute()
    {
        _work.Check();
        if (_query.Text.MatchesNothing || _query.AfterTicks > _upper)
        {
            return;
        }

        var leaves = _reader.Leaves
            .Where(context => context.AtomicReader.NumDocs > 0)
            .Select(context => (Context: context, Info: LeafTimeInfo.Of(context.AtomicReader)))
            .OrderByDescending(l => l.Info.MaxTicks)
            .ToList();
        _scopeLeads = _form == FilterForm.ConversationDriven;
        if (_scopeLeads)
        {
            _counter = new ScopeCounter(_query.Scopes);
        }

        if (_runnerAfter <= 0)
        {
            StartRunner();
        }

        var batch = new List<(AtomicReaderContext Context, LeafTimeInfo Info)>();
        for (int i = 0; i < leaves.Count; i++)
        {
            (AtomicReaderContext context, LeafTimeInfo info) = leaves[i];
            _work.Check();
            if (info.MaxTicks < _query.AfterTicks || _top.Beats(ResultKey.BestAt(Math.Min(info.MaxTicks, _upper))))
            {
                break;
            }

            // Every visible document of every scope has been read (in this or a newer segment): older segments hold
            // none of them.
            PayCount();
            if (_counter is { Done: true })
            {
                break;
            }

            // A segment newer than anything that can still be a result (a later page's cursor day, a `before` bound):
            // none of its documents is offered, but its scope documents still count, since a scope's visible range is
            // a range of seqs, not of times. A recent message, or an edit or a placeholder re-added at the newest end,
            // would otherwise keep its scope's count from completing and the scope would be read to the end of every
            // older segment. It goes to the deferred count.
            if (info.MinTicks > _upper)
            {
                Defer(context.AtomicReader);
                continue;
            }

            // A term-form walk that has already done a lot of work without filling its page is reading most of the
            // index (rare matches, or none: a conjunction of common words): its next segments are walked side by side.
            // The deferred count's postings are not the walk's: they do not bring the threshold nearer.
            if (_form == FilterForm.TermDriven && _policy.Parallelism > 1 && _work.Postings - _work.Counted + _work.Advances >= _policy.ParallelAfter)
            {
                batch.Clear();
                for (; i < leaves.Count && batch.Count < _policy.Parallelism; i++)
                {
                    if (leaves[i].Info.MaxTicks < _query.AfterTicks || _top.Beats(ResultKey.BestAt(Math.Min(leaves[i].Info.MaxTicks, _upper))))
                    {
                        break;
                    }

                    if (leaves[i].Info.MinTicks <= _upper)
                    {
                        batch.Add(leaves[i]);
                    }
                }

                WalkSideBySide(batch);
                i--;
                continue;
            }

            WalkLeaf(context, info, _top, _work, main: true, runner: _runner, positions: null, scopeLeads: _scopeLeads);
        }
    }

    /// <summary>The other scan runs beside the chosen one from now on; the count starts if it had not (the term form).</summary>
    private void StartRunner()
    {
        _runner = true;
        if (_counter is null)
        {
            _counter = new ScopeCounter(_query.Scopes);
            _countFrom = WalkUnits;
        }
    }

    /// <summary>
    /// Puts a whole segment on the deferred count (its windows are chosen once its scopes are looked up; scopes the walk
    /// has looked up already are not looked up again).
    /// </summary>
    private void Defer(AtomicReader leaf, LeafScopes? scopes = null)
    {
        _deferred.AddSegment(scopes ?? new LeafScopes(leaf, _query.Scopes));
        _work.Deferred++;
    }

    /// <summary>Lets the deferred count read what its allowance permits (<see cref="QueryPolicy.CountAhead"/> plus the walk's work since the count started).</summary>
    private void PayCount()
    {
        if (_counter is null || _deferred.Empty || _counter.Done)
        {
            return;
        }

        long allowance = Add(_policy.CountAhead, Math.Max(0, WalkUnits - _countFrom));
        if (allowance <= _countUnits)
        {
            return;
        }

        long before = _work.Units;
        _deferred.Run(_counter, _query.Scopes, _work, Add(before, allowance - _countUnits));
        _countUnits += _work.Units - before;
    }

    /// <summary>
    /// Walks <paramref name="batch"/>'s segments on several threads, each into its own copy of the collected results (so
    /// each stops as early as the results so far allow) and with its own work counters, then merges what each found in
    /// its segment. Every result of a segment is in its copy's top or beaten there by results that also reach the merged
    /// top, so the merged top is the one a walk of the segments one after the other would collect. The segments are not
    /// counted.
    /// </summary>
    private void WalkSideBySide(List<(AtomicReaderContext Context, LeafTimeInfo Info)> batch)
    {
        var tops = new TopResults[batch.Count];
        var works = new QueryWork[batch.Count];
        for (int b = 0; b < batch.Count; b++)
        {
            tops[b] = _top.Copy();
            works[b] = _work.Fork();
        }

        bool runner = _runner;
        bool scopeLeads = _scopeLeads;
        int[]? positions = null;
        if (runner)
        {
            // Shared, read only, by the threads' scope scans: built here, on the walk's thread.
            _ = _query.Scopes.SortedTerms;
            positions = [.. _counter?.Open ?? ScopeCounter.AllOpen(_query.Scopes)];
        }

        try
        {
            Parallel.For(0, batch.Count, new ParallelOptions { MaxDegreeOfParallelism = _policy.Parallelism }, b =>
                WalkLeaf(batch[b].Context, batch[b].Info, tops[b], works[b], main: false, runner, positions, scopeLeads));
        }
        catch (AggregateException failed) when (failed.InnerExceptions.Count > 0)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failed.InnerExceptions[0]).Throw();
        }
        finally
        {
            foreach (QueryWork work in works)
            {
                _work.Join(work);
            }
        }

        for (int b = 0; b < batch.Count; b++)
        {
            // What the copy held already (results of earlier segments, and the known strict results of a typo list,
            // which can lie in this segment) is in the merged top or was beaten there.
            int ord = batch[b].Context.Ord;
            foreach (Collected found in tops[b].Items)
            {
                if (found.Leaf == ord && !_top.Items.Any(held => held.Leaf == ord && held.Doc == found.Doc))
                {
                    _top.Offer(found);
                }
            }
        }
    }

    /// <summary>
    /// Walks one segment. <paramref name="main"/>: on the walk's thread, which counts, defers and may start the other scan;
    /// otherwise (side by side) <paramref name="runner"/> says whether the other scan runs and <paramref name="positions"/>
    /// which scopes the scope scan looks up.
    /// </summary>
    private void WalkLeaf(AtomicReaderContext context, LeafTimeInfo info, TopResults top, QueryWork work, bool main, bool runner, int[]? positions, bool scopeLeads)
    {
        AtomicReader leaf = context.AtomicReader;
        work.Segments++;
        var requirements = SegmentRequirements.Create(leaf, _requirements, work);
        SegmentRequirements[]? alternatives = null;

        // The lead first, as before m3-search-skew: the term scan opens it anyway, and a follower without documents stops
        // its leapfrog at the lead's first document of a window, so the other requirements are not looked up for it.
        bool empty = requirements.Impossible;
        if (!empty && _alternatives is not null)
        {
            alternatives = [.. _alternatives.Select(a => SegmentRequirements.Create(leaf, a, work)).Where(a => !a.Impossible)];
            empty = alternatives.Length == 0;
        }

        LeafScopes? scopes = null;
        long count = empty ? 0 : alternatives?.Sum(a => a.LeadCount) ?? requirements.LeadCount;
        if (!empty && _form == FilterForm.ConversationDriven)
        {
            scopes = new LeafScopes(leaf, _query.Scopes);
            scopes.Enter(_counter!.Open, work, long.MaxValue);
            if (scopes.Present.Count == 0)
            {
                return; // No open scope has a document here: nothing to offer or to count.
            }

            count = scopes.Count;
        }

        // The scope scan would read every visible document of the segment (more than a single pass) before its checks
        // reject them: the other requirements are looked up too, a dictionary lookup per term, and an empty one skips the
        // segment (m3-search-skew).
        if (!empty && scopeLeads && count > _policy.SinglePass)
        {
            empty = requirements.AnyEmpty || (alternatives is not null && alternatives.All(a => a.AnyEmpty));
        }

        if (empty)
        {
            // Nothing here can be a result: only the count may need the segment.
            if (main)
            {
                Defer(leaf, scopes);
            }

            return;
        }

        scopes ??= new LeafScopes(leaf, _query.Scopes);

        var checks = new LeafChecks(this, leaf, context.Ord, top, work);
        var scan = new ScopeScan(checks, scopes, requirements, main ? this : null, positions);
        var term = new TermScan(checks, requirements.Fork(), alternatives);
        int maxDoc = leaf.MaxDoc;
        if (count <= _policy.SinglePass)
        {
            Race(scan, term, 0, maxDoc, main, runner, ref scopeLeads);
            return;
        }

        int end = maxDoc;
        long window = Math.Max(_policy.MinWindow, maxDoc / 4_096);
        while (end > 0)
        {
            work.Check();
            int start = (int)(Math.Max(0, end - window) / LeafTimeInfo.Block * LeafTimeInfo.Block);
            Race(scan, term, start, end, main, runner, ref scopeLeads);
            if (start == 0 || (main && _counter is { Done: true }))
            {
                break;
            }

            long before = info.MaxTicksBefore(start);
            if (before < _query.AfterTicks || top.Beats(ResultKey.BestAt(Math.Min(before, _upper))))
            {
                break;
            }

            end = start;
            window = Math.Min(2 * window, int.MaxValue);
        }
    }

    /// <summary>
    /// Reads the window [<paramref name="from"/>, <paramref name="to"/>) with the chosen form's scan and, once the other
    /// scan runs, with both in turns until one has read all of it. A window the scope scan did not finish goes to the
    /// deferred count (on the walk's thread).
    /// </summary>
    private void Race(ScopeScan scan, TermScan term, int from, int to, bool main, bool runner, ref bool scopeLeads)
    {
        scan.Begin(from, to);
        term.Begin(from, to);
        WindowScan chosen = scopeLeads ? scan : term;
        WindowScan other = scopeLeads ? term : scan;
        long turn = (long)_policy.RunnerRatio * _policy.RunnerChunk;
        WindowScan finished;
        while (true)
        {
            if (chosen.Step(turn))
            {
                finished = chosen;
                break;
            }

            if (main && !_runner && WalkUnits >= _runnerAfter)
            {
                StartRunner();
            }

            if ((main ? _runner : runner) && other.Step(_policy.RunnerChunk))
            {
                finished = other;
                scan.Checks.Work.RunnerWindows++;

                // The other scan was cheaper here: it leads the next windows (of this segment and, on the walk's
                // thread, of the later ones) until the scan beside it finishes one first.
                scopeLeads = !scopeLeads;
                if (main)
                {
                    _scopeLeads = scopeLeads;
                }

                break;
            }

            if (main)
            {
                PayCount();
            }
        }

        if (main && finished == term)
        {
            _deferred.Add(scan.Scopes, from, to);
        }
    }

    /// <summary>One segment's doc values and the checks every offered document passes, into one top and one work counter.</summary>
    private sealed class LeafChecks
    {
        private readonly QueryWalk _walk;
        private readonly AtomicReader _leaf;
        private readonly int _ord;
        private readonly TopResults _top;
        private readonly IBits? _live;
        private readonly NumericDocValues _ticks;
        private readonly NumericDocValues _convHigh;
        private readonly NumericDocValues _convLow;
        private readonly NumericDocValues _seq;
        private readonly NumericDocValues _senderHigh;
        private readonly NumericDocValues _senderLow;
        private readonly NumericDocValues _idHigh;
        private readonly NumericDocValues _idLow;
        private readonly NumericDocValues _placeholder;

        public LeafChecks(QueryWalk walk, AtomicReader leaf, int ord, TopResults top, QueryWork work)
        {
            _walk = walk;
            _leaf = leaf;
            _ord = ord;
            _top = top;
            Work = work;
            _live = leaf.LiveDocs;
            _ticks = LeafValues.Required(leaf, IndexFields.Ticks);
            _convHigh = LeafValues.Required(leaf, IndexFields.ConversationHigh);
            _convLow = LeafValues.Required(leaf, IndexFields.ConversationLow);
            _seq = LeafValues.Required(leaf, IndexFields.Seq);

            // A segment of placeholders only (deleted messages, P20 (dz)) has no sender values: they read as 0.
            _senderHigh = leaf.GetNumericDocValues(IndexFields.SenderHigh) ?? DocValues.EMPTY_NUMERIC;
            _senderLow = leaf.GetNumericDocValues(IndexFields.SenderLow) ?? DocValues.EMPTY_NUMERIC;
            _idHigh = LeafValues.Required(leaf, IndexFields.IdHigh);
            _idLow = LeafValues.Required(leaf, IndexFields.IdLow);
            _placeholder = IndexFields.PlaceholderMarks(leaf);
        }

        public QueryWork Work { get; }

        public CompiledQuery Query => _walk._query;

        /// <summary>
        /// Offers one document to the filters, the access check, the text and the cursor. <paramref name="matcher"/> is
        /// the calling scan's own (forward-only iterators: each scan offers its documents in ascending order).
        /// </summary>
        public void Offer(int doc, ref ClauseMatcher? matcher)
        {
            CompiledQuery query = _walk._query;
            TopResults top = _top;
            QueryWork work = Work;
            work.Candidates++;
            work.Step();
            if (_live is not null && !_live.Get(doc))
            {
                return;
            }

            long t = _ticks.Get(doc);
            if (t < query.AfterTicks || t > _walk._upper || top.Beats(ResultKey.BestAt(t)))
            {
                return;
            }

            // The authorization check and the visibility rule (T10, P20 (ea)): every form's candidates pass it, so no
            // form can return a document outside the scopes, below a frontier or above an effective last.
            if (!query.Scopes.Allows(_convHigh.Get(doc), _convLow.Get(doc), _seq.Get(doc)))
            {
                return;
            }

            // A deleted message's placeholder is never a result, whatever the query's shape (it has no text, but a
            // query without text would otherwise accept it).
            if (_placeholder.Get(doc) != 0)
            {
                return;
            }

            if (query.Senders is not null && !query.Senders.Contains((_senderHigh.Get(doc), _senderLow.Get(doc))))
            {
                return;
            }

            matcher ??= new ClauseMatcher(_leaf, query);
            int matchClass = matcher.Match(doc);
            if (matchClass == MatchClass.None)
            {
                return;
            }

            // With the strict results known and collected, only the typo class is looked for.
            if (_walk._alternatives is not null && matchClass != MatchClass.Typo)
            {
                return;
            }

            var key = new ResultKey(t, matchClass, _idHigh.Get(doc), _idLow.Get(doc));
            if (_walk._cursor is ResultKey cursor && ResultKey.Compare(key, cursor) <= 0)
            {
                return;
            }

            top.Offer(new Collected(key, _ord, doc));
        }
    }

    /// <summary>
    /// One way of reading a window, in turns: <see cref="Step"/> reads about <c>budget</c> units
    /// (<see cref="QueryWork.Units"/>) more and says whether the window is done (every candidate of the scan offered).
    /// </summary>
    private abstract class WindowScan(LeafChecks checks)
    {
        private ClauseMatcher? _matcher;

        public LeafChecks Checks { get; } = checks;

        protected int From { get; private set; }

        protected int To { get; private set; }

        public virtual void Begin(int from, int to)
        {
            From = from;
            To = to;
            _matcher = null; // forward-only iterators: a window before the last one needs new ones
        }

        public abstract bool Step(long budget);

        protected void Offer(int doc) => Checks.Offer(doc, ref _matcher);
    }

    /// <summary>
    /// The scope scan (the conversation form's): the window's visible documents of the open scopes, counted on the walk's
    /// thread (P20 (dz)), then those the requirements hold, by leapfrog over the two ascending lists.
    /// </summary>
    private sealed class ScopeScan(LeafChecks checks, LeafScopes scopes, SegmentRequirements requirements, QueryWalk? main, int[]? positions) : WindowScan(checks)
    {
        private readonly List<int> _candidates = [];
        private TermsEnum? _terms;
        private DocsEnum? _docs;
        private Conjunction? _required;
        private bool _checking;
        private int _entry;
        private bool _started;
        private int _doc;
        private int _i;

        public LeafScopes Scopes => scopes;

        public override void Begin(int from, int to)
        {
            base.Begin(from, to);
            _candidates.Clear();
            _required = null;
            _checking = false;
            _entry = 0;
            _started = false;
            _i = 0;
        }

        public override bool Step(long budget)
        {
            QueryWork work = Checks.Work;
            long stop = Add(work.Units, budget);
            ScopeCounter? counter = main?._counter;
            if (!scopes.Entered && !scopes.Enter(counter?.Open ?? positions ?? ScopeCounter.AllOpen(Checks.Query.Scopes), work, stop))
            {
                return false;
            }

            if (!_checking)
            {
                if (!Collect(counter, work, stop))
                {
                    return false;
                }

                _candidates.Sort();
                _checking = true;
            }

            return Check(work, stop);
        }

        /// <summary>Reads the scopes' postings in the window: every visible one is a candidate and, when counted, counts its seq once.</summary>
        private bool Collect(ScopeCounter? counter, QueryWork work, long stop)
        {
            List<(int Position, TermState State)> present = scopes.Present;
            ScopeFilter filter = Checks.Query.Scopes;
            int[] order = filter.SortedOrder;
            NumericDocValues seq = scopes.Seq;
            while (_entry < present.Count)
            {
                (int p, TermState state) = present[_entry];
                int scope = order[p];
                if (counter is not null && counter.Closed(scope))
                {
                    _entry++;
                    _started = false;
                    continue; // Every seq of its range was seen: no document of it here is visible and unread.
                }

                if (!_started)
                {
                    work.Check();
                    _terms ??= scopes.NewTerms();
                    _terms.SeekExact(filter.SortedTerms[p], state);
                    _docs = _terms.Docs(scopes.Leaf.LiveDocs, _docs, DocsFlags.NONE);
                    _doc = From == 0 ? _docs.NextDoc() : _docs.Advance(From);
                    _started = true;
                }

                while (_doc < To)
                {
                    if (work.Units >= stop)
                    {
                        return false;
                    }

                    work.Postings++;
                    work.Step();
                    int doc = _doc;
                    long q = seq.Get(doc);
                    _doc = _docs!.NextDoc();
                    if (!filter.Visible(scope, q))
                    {
                        continue; // Not visible: neither a candidate nor counted (a gap seq is left out of the target).
                    }

                    _candidates.Add(doc);
                    if (counter is not null && counter.Count(scope, q))
                    {
                        break; // Its count is complete: the rest of its documents are not visible.
                    }
                }

                _entry++;
                _started = false;
            }

            return true;
        }

        private bool Check(QueryWork work, long stop)
        {
            if (_candidates.Count == 0)
            {
                return true;
            }

            _required ??= requirements.Open(work, leads: false);
            while (_i < _candidates.Count)
            {
                if (work.Units >= stop)
                {
                    return false;
                }

                int doc = _candidates[_i];
                if (_required is null)
                {
                    Offer(doc);
                    _i++;
                    continue;
                }

                int at = _required.Check(doc);
                if (at == doc)
                {
                    Offer(doc);
                    _i++;
                }
                else if (at == DocIdSetIterator.NO_MORE_DOCS)
                {
                    return true;
                }
                else
                {
                    _i = Next(_candidates, _i + 1, at);
                }
            }

            return true;
        }

        /// <summary>The first index at or after <paramref name="i"/> whose doc id is at least <paramref name="target"/>.</summary>
        private static int Next(List<int> sorted, int i, int target)
        {
            int index = sorted.BinarySearch(i, sorted.Count - i, target, null);
            return index < 0 ? ~index : index;
        }
    }

    /// <summary>
    /// The term scan (the term form's): the documents of every requirement in the window, a leapfrog led by the rarest
    /// one; for a typo-tolerant list whose strict results are known, the union of the conjunctions led by each clause's
    /// alternatives.
    /// </summary>
    private sealed class TermScan(LeafChecks checks, SegmentRequirements requirements, SegmentRequirements[]? alternatives) : WindowScan(checks)
    {
        private readonly List<int> _union = [];
        private Conjunction? _conjunction;
        private bool _opened;
        private int _next;
        private int _alternative;
        private bool _offering;
        private int _i;
        private int _last;

        public override void Begin(int from, int to)
        {
            base.Begin(from, to);
            _conjunction = null;
            _opened = false;
            _next = from;
            _union.Clear();
            _alternative = 0;
            _offering = false;
            _i = 0;
            _last = -1;
        }

        public override bool Step(long budget)
        {
            QueryWork work = Checks.Work;
            long stop = Add(work.Units, budget);
            return alternatives is not null ? Alternatives(work, stop) : Required(work, stop);
        }

        private bool Required(QueryWork work, long stop)
        {
            if (!_opened)
            {
                _conjunction = requirements.Open(work, leads: true);
                _opened = true;
            }

            if (_conjunction is null)
            {
                // No requirement: every document of the window is a candidate.
                while (_next < To)
                {
                    if (work.Units >= stop)
                    {
                        return false;
                    }

                    work.Postings++;
                    work.Step();
                    Offer(_next++);
                }

                return true;
            }

            for (int doc = _conjunction.Next(_next, To, stop); doc < To; doc = _conjunction.Next(_next, To, stop))
            {
                if (doc == Conjunction.Paused)
                {
                    return false;
                }

                Offer(doc);
                _next = doc + 1;
                if (work.Units >= stop)
                {
                    return false;
                }
            }

            return true;
        }

        private bool Alternatives(QueryWork work, long stop)
        {
            if (!_offering)
            {
                while (_alternative < alternatives!.Length)
                {
                    _conjunction ??= alternatives[_alternative].Open(work, leads: true)!;
                    for (int doc = _conjunction.Next(_next, To, stop); doc < To; doc = _conjunction.Next(_next, To, stop))
                    {
                        if (doc == Conjunction.Paused)
                        {
                            return false;
                        }

                        _union.Add(doc);
                        _next = doc + 1;
                        if (work.Units >= stop)
                        {
                            return false;
                        }
                    }

                    _alternative++;
                    _conjunction = null;
                    _next = From;
                }

                _union.Sort();
                _offering = true;
            }

            // Ascending and each document once.
            while (_i < _union.Count)
            {
                if (work.Units >= stop)
                {
                    return false;
                }

                int doc = _union[_i++];
                if (doc != _last)
                {
                    Offer(doc);
                    _last = doc;
                }
            }

            return true;
        }
    }
}

/// <summary>
/// A query's work and its cancellation (P20 (ed)): the counters the walk's log line reports, and a check of the token
/// every <see cref="CheckEvery"/> units of work, so a query the api node gave up on stops within a bounded amount of
/// work in every loop (both forms, the candidate collection, the typo expansion). One query, one thread.
/// </summary>
internal sealed class QueryWork(CancellationToken cancellationToken, Action? probe = null)
{
    /// <summary>Units of work (postings, candidates, dictionary terms) between two checks of the token.</summary>
    public const int CheckEvery = 1_024;

    private int _sinceCheck;

    /// <summary>Segments visited.</summary>
    public long Segments { get; set; }

    /// <summary>Term dictionary lookups (driving stems or conversation terms).</summary>
    public long Seeks { get; set; }

    /// <summary>Postings read (driving postings, or the scopes' conversation postings).</summary>
    public long Postings { get; set; }

    /// <summary>Candidates checked (offered to the access check, the filters and the text).</summary>
    public long Candidates { get; set; }

    /// <summary>
    /// Moves of the requirements' iterators that do not lead the walk: the followers of the term form's conjunction, and
    /// the whole conjunction in the conversation form (m3-search-speed).
    /// </summary>
    public long Advances { get; set; }

    /// <summary>Segments put on the deferred count unread (m3-search-skew).</summary>
    public long Deferred { get; set; }

    /// <summary>Windows the other form's scan finished first (m3-search-skew).</summary>
    public long RunnerWindows { get; set; }

    /// <summary>Postings the deferred count read (m3-search-skew; included in <see cref="Postings"/>).</summary>
    public long Counted { get; set; }

    /// <summary>
    /// The work as one number, each kind weighted by about its time (<see cref="FormSelection"/>'s constants): a posting or
    /// an advance 1, a candidate 2, a dictionary lookup 8. The walk's turns and allowances are counted in it.
    /// </summary>
    public long Units => Postings + Advances + (2 * Candidates) + (8 * Seeks);

    /// <summary>Counters of their own for a part of the walk on another thread, with the same cancellation.</summary>
    public QueryWork Fork() => new(cancellationToken, probe);

    /// <summary>Adds a fork's counters.</summary>
    public void Join(QueryWork fork)
    {
        Segments += fork.Segments;
        Seeks += fork.Seeks;
        Postings += fork.Postings;
        Candidates += fork.Candidates;
        Advances += fork.Advances;
        Deferred += fork.Deferred;
        RunnerWindows += fork.RunnerWindows;
        Counted += fork.Counted;
    }

    /// <summary>One unit of work; checks the token every <see cref="CheckEvery"/> units.</summary>
    public void Step()
    {
        if (++_sinceCheck >= CheckEvery)
        {
            Check();
        }
    }

    /// <summary>Checks the token now (between segments, windows and scopes).</summary>
    public void Check()
    {
        _sinceCheck = 0;
        probe?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
    }
}

/// <summary>A segment's doc values the walk cannot do without.</summary>
internal static class LeafValues
{
    public static NumericDocValues Required(AtomicReader leaf, string field) =>
        leaf.GetNumericDocValues(field) ?? throw new InvalidOperationException($"The index segment has no '{field}' doc values.");
}

/// <summary>
/// The scopes of one segment (m3-search-skew): each scope still open when the segment is first needed is looked up once
/// in the segment's conversation terms, in turns (<see cref="Enter"/>); the scope scan and the deferred count read the
/// postings of those present, each with its own iterators.
/// </summary>
internal sealed class LeafScopes(AtomicReader leaf, ScopeFilter filter)
{
    private int[]? _positions;
    private int _next;
    private TermsEnum? _lookup;
    private NumericDocValues? _seq;

    public AtomicReader Leaf { get; } = leaf;

    /// <summary>Every scope to look up has been looked up.</summary>
    public bool Entered { get; private set; }

    /// <summary>The scopes with documents in the segment (<see cref="ScopeFilter.SortedTerms"/> positions) and their term states.</summary>
    public List<(int Position, TermState State)> Present { get; } = [];

    /// <summary>Postings of the present scopes (deleted documents included).</summary>
    public long Count { get; private set; }

    /// <summary>The segment's seq values.</summary>
    public NumericDocValues Seq => _seq ??= LeafValues.Required(Leaf, IndexFields.Seq);

    /// <summary>A new enumerator over the segment's conversation terms (only when some scope is present).</summary>
    public TermsEnum NewTerms() => Leaf.GetTerms(IndexFields.Conversation)!.GetEnumerator();

    /// <summary>
    /// Looks up the scopes at <paramref name="positions"/> (read once, on the first call) until the work reaches
    /// <paramref name="stop"/>; true when all are looked up.
    /// </summary>
    public bool Enter(IReadOnlyList<int> positions, QueryWork work, long stop)
    {
        if (Entered)
        {
            return true;
        }

        if (_positions is null)
        {
            _positions = [.. positions];
            Terms? terms = Leaf.GetTerms(IndexFields.Conversation);
            if (terms is null)
            {
                Entered = true;
                return true;
            }

            _lookup = terms.GetEnumerator();
        }

        BytesRef[] sorted = filter.SortedTerms;
        while (_next < _positions.Length)
        {
            if (work.Units >= stop)
            {
                return false;
            }

            int p = _positions[_next++];
            work.Check();
            work.Seeks++;
            if (_lookup!.SeekExact(sorted[p]))
            {
                Present.Add((p, _lookup.GetTermState()));
                Count += _lookup.DocFreq;
            }
        }

        Entered = true;
        _lookup = null;
        return true;
    }
}

/// <summary>
/// The deferred count (m3-search-skew): segments and windows the walk has finished offering, or that cannot hold a result,
/// whose scope documents were not counted. They are counted newest first, in turns, as the walk's allowance permits; each
/// is looked up and read once. The count's bits make reading a document twice harmless.
/// </summary>
internal sealed class DeferredCount(QueryPolicy policy)
{
    private readonly List<(LeafScopes Scopes, int From, int To, bool Whole)> _regions = [];
    private int _head;
    private LeafScopes? _current;
    private TermsEnum? _terms;
    private DocsEnum? _docs;
    private int _entry;
    private bool _started;
    private int _doc;

    public bool Empty => _head == _regions.Count;

    /// <summary>A window the walk has finished offering.</summary>
    public void Add(LeafScopes scopes, int from, int to) => _regions.Add((scopes, from, to, false));

    /// <summary>
    /// A whole segment: once its scopes are looked up, read in one pass when they have at most
    /// <see cref="QueryPolicy.SinglePass"/> postings there, else in the walk's backward windows (as the walk would read it).
    /// </summary>
    public void AddSegment(LeafScopes scopes) => _regions.Add((scopes, 0, scopes.Leaf.MaxDoc, true));

    /// <summary>Counts until the work reaches <paramref name="stop"/>, the regions run out or no scope is open.</summary>
    public void Run(ScopeCounter counter, ScopeFilter filter, QueryWork work, long stop)
    {
        int[] order = filter.SortedOrder;
        while (_head < _regions.Count && !counter.Done && work.Units < stop)
        {
            (LeafScopes scopes, int from, int to, bool whole) = _regions[_head];
            if (!scopes.Enter(counter.Open, work, stop))
            {
                return;
            }

            if (whole)
            {
                Expand(scopes);
                continue;
            }

            if (!ReferenceEquals(_current, scopes))
            {
                _current = scopes;
                _terms = scopes.Present.Count > 0 ? scopes.NewTerms() : null;
            }

            NumericDocValues? seq = scopes.Present.Count > 0 ? scopes.Seq : null;
            while (_entry < scopes.Present.Count)
            {
                (int p, TermState state) = scopes.Present[_entry];
                int scope = order[p];
                if (!counter.Counting(scope))
                {
                    _entry++;
                    _started = false;
                    continue; // Complete, or not counted at all.
                }

                if (!_started)
                {
                    work.Check();
                    _terms!.SeekExact(filter.SortedTerms[p], state);
                    _docs = _terms.Docs(scopes.Leaf.LiveDocs, _docs, DocsFlags.NONE);
                    _doc = from == 0 ? _docs.NextDoc() : _docs.Advance(from);
                    _started = true;
                }

                while (_doc < to)
                {
                    if (work.Units >= stop)
                    {
                        return;
                    }

                    work.Postings++;
                    work.Counted++;
                    work.Step();
                    long q = seq!.Get(_doc);
                    _doc = _docs!.NextDoc();
                    if (filter.Visible(scope, q) && counter.Count(scope, q))
                    {
                        break;
                    }
                }

                _entry++;
                _started = false;
            }

            _regions[_head++] = default; // Read: let its segment go.
            _entry = 0;
            _started = false;
        }
    }

    /// <summary>Replaces the whole-segment entry at the head by the windows it is read in, newest first.</summary>
    private void Expand(LeafScopes scopes)
    {
        int end = scopes.Leaf.MaxDoc;
        var windows = new List<(LeafScopes, int, int, bool)>();
        if (scopes.Count <= policy.SinglePass)
        {
            windows.Add((scopes, 0, end, false));
        }
        else
        {
            long window = Math.Max(policy.MinWindow, end / 4_096);
            while (end > 0)
            {
                int start = (int)(Math.Max(0, end - window) / LeafTimeInfo.Block * LeafTimeInfo.Block);
                windows.Add((scopes, start, end, false));
                end = start;
                window = Math.Min(2 * window, int.MaxValue);
            }
        }

        _regions.RemoveAt(_head);
        _regions.InsertRange(_head, windows);
    }
}

/// <summary>
/// The count of the conversation form (P20 (dz); the measured form, <c>server/tools/Yanki.SearchBench/QueryEngine.cs</c>
/// <c>ConversationDriven</c>): for each countable scope, the seqs of its visible range seen so far, a bit per seq. Every
/// document the scope's visibility rule admits (<see cref="ScopeFilter.Visible"/>: its seq range less the node's open
/// gaps) counts its seq once. A gap seq is not counted: the target (<see cref="ScopeFilter.CountOf"/>) leaves it out. A
/// scope whose count is complete has had every seq of its range read, so it is not read again in older windows or
/// segments; the walk ends when no scope is open.
/// </summary>
/// <remarks>
/// <para><b>Exact whatever the order.</b> Nothing here assumes that doc id order is seq order, or that segments are
/// counted in time order: an edit or a deletion re-adds a document at the newest end, the feed may deliver two rows of a
/// conversation out of seq order, the deferred count reads a segment after older ones. The count is of distinct seqs, so
/// it completes only once every seq of the range has been seen, in whatever order and whatever part of a segment the walk
/// read before it stopped; a document outside the visible range is never counted, and only documents of windows the walk
/// has finished offering (or that cannot be results) are counted, so a complete scope has no visible document left
/// unoffered. When the index lacks a seq of the range (the invariant is broken), the scope's count never completes and
/// it is read to the end of every visited segment, as an uncountable scope is: slower, never wrong. Two live documents
/// with the same seq count once: both are candidates when read, but the count may complete before the second is read.
/// That needs a fault (the index then disagrees with SQL, which holds one message per seq), or a seq placeholder beside a
/// real row: a placeholder the repair wrote for a seq SQL had no row for (<see cref="IndexFields.SeqPlaceholder"/>)
/// cannot meet a real row later, because SQL never gains a row with an old seq (the seq is taken under the
/// conversation's lock in the transaction that inserts the row, and the repair reads after a later seq of the
/// conversation was committed).</para>
/// <para><b>Memory.</b> The seq bits come from one pooled array, at most <see cref="MaxWords"/> words for a query
/// (16.7 million seqs): a scope that does not fit is read like an uncountable one.</para>
/// </remarks>
internal sealed class ScopeCounter : IDisposable
{
    /// <summary>Most 64-bit words of seq bits one query uses (2 MiB).</summary>
    public const int MaxWords = 1 << 18;

    private readonly ScopeFilter _scopes;
    private readonly long[] _remaining;
    private readonly int[] _offset;
    private readonly List<int> _open;
    private int _openCount;
    private bool _stale;
    private long[]? _bits;

    public ScopeCounter(ScopeFilter scopes)
    {
        _scopes = scopes;
        _remaining = new long[scopes.Count];
        _offset = new int[scopes.Count];
        _open = new List<int>(scopes.Count);
        int[] order = scopes.SortedOrder;
        long words = 0;
        for (int p = 0; p < order.Length; p++)
        {
            int scope = order[p];
            long count = scopes.CountOf(scope);
            long need = (scopes.SpanOf(scope) / 64) + 1; // Not (span + 63) / 64: a last seq near long.MaxValue would overflow.
            if (scopes.Countable(scope) && count == 0)
            {
                continue; // Nothing visible: done before the first segment.
            }

            if (scopes.Countable(scope) && words + need <= MaxWords)
            {
                _remaining[scope] = count;
                _offset[scope] = (int)words;
                words += need;
            }
            else
            {
                _remaining[scope] = -1; // Not counted: read to the end of every visited segment.
            }

            _open.Add(p);
        }

        _openCount = _open.Count;
        if (words > 0)
        {
            _bits = System.Buffers.ArrayPool<long>.Shared.Rent((int)words);
            Array.Clear(_bits, 0, (int)words);
        }
    }

    /// <summary>Every scope has had its whole range read: no older segment can hold a visible document.</summary>
    public bool Done => _openCount == 0;

    /// <summary>The <see cref="ScopeFilter.SortedTerms"/> positions of the scopes still open, ascending.</summary>
    public IReadOnlyList<int> Open
    {
        get
        {
            if (_stale)
            {
                _open.RemoveAll(p => _remaining[_scopes.SortedOrder[p]] == 0);
                _stale = false;
            }

            return _open;
        }
    }

    /// <summary>The positions of every scope with something visible (for a walk that does not count).</summary>
    public static int[] AllOpen(ScopeFilter scopes)
    {
        int[] order = scopes.SortedOrder;
        return [.. Enumerable.Range(0, order.Length).Where(p => !scopes.Countable(order[p]) || scopes.CountOf(order[p]) > 0)];
    }

    /// <summary>The scope's count is complete (or it had nothing visible).</summary>
    public bool Closed(int scope) => _remaining[scope] == 0;

    /// <summary>The scope is counted and not complete yet.</summary>
    public bool Counting(int scope) => _remaining[scope] > 0;

    /// <summary>
    /// Counts the visible seq <paramref name="seq"/> of <paramref name="scope"/> once; true when the scope's count is
    /// complete (now or before). A seq seen before (a second live document of one seq, or a document read twice) is not
    /// counted again.
    /// </summary>
    public bool Count(int scope, long seq)
    {
        long remaining = _remaining[scope];
        if (remaining <= 0)
        {
            return remaining == 0;
        }

        long bit = seq - _scopes.CountFrom(scope);
        ref long word = ref _bits![_offset[scope] + (int)(bit >> 6)];
        long mask = 1L << (int)(bit & 63);
        if ((word & mask) != 0)
        {
            return false;
        }

        word |= mask;
        if (--_remaining[scope] > 0)
        {
            return false;
        }

        _openCount--;
        _stale = true;
        return true;
    }

    public void Dispose()
    {
        if (_bits is not null)
        {
            System.Buffers.ArrayPool<long>.Shared.Return(_bits);
            _bits = null;
        }
    }
}
