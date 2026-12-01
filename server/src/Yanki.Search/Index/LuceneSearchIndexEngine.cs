using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Search;
using Yanki.Search.Analysis;
using Yanki.Search.Query;

namespace Yanki.Search.Index;

/// <summary>
/// The embedded Lucene.NET index (T9, T10; <see cref="ISearchIndexEngine"/>). Opens one handle per directory and
/// refuses a second open of the same directory in the process (Lucene's write lock refuses one from another process).
/// Checks the Turkish culture before the first index is opened (P18 (d)).
/// </summary>
internal sealed class LuceneSearchIndexEngine : ISearchIndexEngine
{
    private readonly ConcurrentDictionary<string, byte> _open = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger _logger;
    private readonly SearchIndexMetrics _metrics;
    private readonly TimeProvider _time;
    private readonly QueryPolicy _policy;

    public LuceneSearchIndexEngine(ILogger<LuceneSearchIndexEngine> logger, IMeterFactory meterFactory, TimeProvider time, IOptions<SearchOptions> options)
        : this(logger, meterFactory, time, QueryPolicy.ForOptions(options?.Value.ForceFilterForm))
    {
    }

    internal LuceneSearchIndexEngine(ILogger logger, IMeterFactory meterFactory, TimeProvider time, QueryPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(policy);
        _logger = logger;
        _metrics = new SearchIndexMetrics(meterFactory);
        _time = time;
        _policy = policy;
        if (policy.ForcedForm is FilterForm forced)
        {
            SearchIndexLog.FilterFormForced(logger, forced);
        }
    }

    /// <inheritdoc />
    public ValueTask<ISearchIndexHandle> OpenAsync(string directory, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Path.IsPathFullyQualified(directory))
        {
            throw new ArgumentException("The search index directory must be a fully qualified path.", nameof(directory));
        }

        cancellationToken.ThrowIfCancellationRequested();
        TurkishCulture.EnsureAvailable();
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!_open.TryAdd(path, 0))
        {
            throw new InvalidOperationException("The search index directory is already open in this process.");
        }

        try
        {
            ISearchIndexHandle handle = LuceneSearchIndexHandle.Open(path, _policy, _metrics, _time, _logger, () => _open.TryRemove(path, out _));
            return ValueTask.FromResult(handle);
        }
        catch
        {
            _open.TryRemove(path, out _);
            throw;
        }
    }
}
