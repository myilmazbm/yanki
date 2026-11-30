using System.Globalization;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Yanki.Search.Feed;

namespace Yanki.Search.Hosting;

/// <summary>
/// The layout of a search node's index directory (<c>Yanki:Search:IndexDirectory</c>, T9):
/// <list type="bullet">
/// <item><c>gen-&lt;utc&gt;-&lt;rand&gt;\</c>: one index each (a generation). One serves; a rebuild writes another beside it.</item>
/// <item><c>current</c>: the name of the serving generation. Replaced atomically (write a temporary file, then rename over
/// it): a swap is this one rename, so a crash leaves either the old or the new generation current, never neither.</item>
/// <item><c>rebuild.lock</c>: held open exclusively by whoever rebuilds (the service or <c>yanki search rebuild</c>).</item>
/// <item><c>rebuild.json</c>: when the last rebuild started and completed and how many documents it wrote.</item>
/// <item><c>&lt;generation&gt;.feed.json</c>: the feed's state at its last commit (<see cref="FeedState"/>).</item>
/// <item><c>&lt;generation&gt;.open</c>: held open exclusively by the process that serves or builds that generation.</item>
/// </list>
/// A generation that is not current is a leftover (a rebuild that did not finish, or the old index of a completed swap)
/// and is deleted by whoever holds the rebuild lock, and by the service once it has switched away from it; a generation
/// whose <c>.open</c> marker another process holds is never deleted.
/// </summary>
public sealed class SearchIndexRoot
{
    /// <summary>Prefix of generation directory names.</summary>
    public const string GenerationPrefix = "gen-";

    private const string CurrentFile = "current";
    private const string LockFile = "rebuild.lock";
    private const string RebuildFile = "rebuild.json";
    private const string GapsSuffix = ".feed.json";
    private const string TempSuffix = ".tmp";
    private const string MarkerSuffix = ".open";

    /// <summary>Opens the root at <paramref name="path"/> (fully qualified; nothing is created).</summary>
    public SearchIndexRoot(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!System.IO.Path.IsPathFullyQualified(path))
        {
            throw new ArgumentException("The search index directory must be a fully qualified path.", nameof(path));
        }

        Path = System.IO.Path.TrimEndingDirectorySeparator(path);
    }

    /// <summary>The root directory.</summary>
    public string Path { get; }

    /// <summary>
    /// Expands environment variables in the configured directory; null when the result is not a fully qualified path.
    /// </summary>
    public static string? Resolve(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return null;
        }

        string expanded = Environment.ExpandEnvironmentVariables(configured.Trim());
        return expanded.Contains('%', StringComparison.Ordinal) || !System.IO.Path.IsPathFullyQualified(expanded) ? null : expanded;
    }

    /// <summary>
    /// Creates the root when it does not exist. On Windows a new root gets a protected ACL: full control for the
    /// service's own account, SYSTEM and Administrators, nothing inherited (the files hold message text, T9). An
    /// existing root is left as it is; <c>yanki doctor</c> reports a wider ACL.
    /// </summary>
    public void EnsureCreated()
    {
        if (Directory.Exists(Path))
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            using WindowsIdentity self = WindowsIdentity.GetCurrent();
            foreach (IdentityReference identity in new IdentityReference[]
                     {
                         self.User!,
                         new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                         new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                     })
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    identity,
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            }

            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            new DirectoryInfo(Path).Create(security);
        }
        else
        {
            Directory.CreateDirectory(Path);
        }
    }

    /// <summary>The full path of generation <paramref name="name"/>.</summary>
    public string GenerationPath(string name) => System.IO.Path.Combine(Path, name);

    /// <summary>The serving generation's name, or null when there is none (no pointer, or it names no directory).</summary>
    public string? ReadCurrent()
    {
        string file = System.IO.Path.Combine(Path, CurrentFile);
        string name;
        try
        {
            name = File.ReadAllText(file).Trim();
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }

        return IsGenerationName(name) && Directory.Exists(GenerationPath(name)) ? name : null;
    }

    /// <summary>Creates a new, empty generation directory and returns its name.</summary>
    public string CreateGeneration(DateTime utcNow)
    {
        string name = string.Create(
            CultureInfo.InvariantCulture,
            $"{GenerationPrefix}{utcNow:yyyyMMdd'T'HHmmssfff}-{Random.Shared.Next(0x10000):x4}");
        Directory.CreateDirectory(GenerationPath(name));
        return name;
    }

    /// <summary>Makes <paramref name="name"/> the serving generation (the swap): one atomic rename.</summary>
    public void SetCurrent(string name)
    {
        if (!IsGenerationName(name) || !Directory.Exists(GenerationPath(name)))
        {
            throw new InvalidOperationException("Only an existing generation can become current.");
        }

        WriteAtomically(System.IO.Path.Combine(Path, CurrentFile), name);
    }

    /// <summary>
    /// Takes the rebuild lock; null when another process (or another rebuild of this one) holds it. Dispose to release.
    /// </summary>
    public IDisposable? TryLockRebuild()
    {
        try
        {
            return new FileStream(
                System.IO.Path.Combine(Path, LockFile),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Deletes every generation except the current one and <paramref name="keep"/>, with their gap files, and leftover
    /// temporary files. Call only while holding the rebuild lock (a running rebuild's generation is not current yet).
    /// </summary>
    /// <returns>Generations that could not be deleted (open in another process).</returns>
    public IReadOnlyList<string> DeleteLeftovers(string? keep)
    {
        string? current = ReadCurrent();
        var failed = new List<string>();
        foreach (string directory in Directory.EnumerateDirectories(Path, GenerationPrefix + "*"))
        {
            string name = System.IO.Path.GetFileName(directory);
            if (name == current || name == keep)
            {
                continue;
            }

            if (!TryDeleteGeneration(name))
            {
                failed.Add(name);
            }
        }

        foreach (string file in Directory.EnumerateFiles(Path, "*" + TempSuffix))
        {
            TryDeleteFile(file);
        }

        foreach (string suffix in new[] { GapsSuffix, MarkerSuffix })
        {
            foreach (string file in Directory.EnumerateFiles(Path, GenerationPrefix + "*" + suffix))
            {
                string name = System.IO.Path.GetFileName(file)[..^suffix.Length];
                if (name != current && name != keep && !Directory.Exists(GenerationPath(name)))
                {
                    TryDeleteFile(file);
                }
            }
        }

        return failed;
    }

    /// <summary>
    /// Marks generation <paramref name="name"/> as open in this process until the result is disposed: no other process
    /// (or code path) deletes a generation while its marker is held, current or not.
    /// </summary>
    public IDisposable HoldOpen(string name) =>
        new FileStream(MarkerPath(name), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1);

    /// <summary>Deletes generation <paramref name="name"/> and its gap file; false when it is current or still open somewhere.</summary>
    public bool TryDeleteGeneration(string name)
    {
        if (!IsGenerationName(name) || name == ReadCurrent())
        {
            return false;
        }

        try
        {
            // Held open by a process that serves it (or rebuilds into it): leave it.
            using (new FileStream(MarkerPath(name), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1))
            {
                string directory = GenerationPath(name);
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }

                TryDeleteFile(GapsPath(name));
            }

            TryDeleteFile(MarkerPath(name));
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The last rebuild's record; null when there is none or it cannot be read.</summary>
    public RebuildRecord? ReadRebuildRecord() => ReadJson<RebuildRecord>(System.IO.Path.Combine(Path, RebuildFile));

    /// <summary>Replaces the rebuild record atomically.</summary>
    public void WriteRebuildRecord(RebuildRecord record) =>
        WriteAtomically(System.IO.Path.Combine(Path, RebuildFile), JsonSerializer.Serialize(record));

    /// <summary>The feed state persisted for <paramref name="generation"/>; null when there is none.</summary>
    public FeedState? ReadFeedState(string generation) => ReadJson<FeedState>(GapsPath(generation));

    /// <summary>
    /// Persists the feed state of <paramref name="generation"/>. Its safe point must describe a commit that is already
    /// durable (a crash between the two leaves an older safe point, the safe side); its gaps are written before the
    /// commit too, so that none is lost while the committed cursor has passed it.
    /// </summary>
    public void WriteFeedState(string generation, FeedState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        WriteAtomically(GapsPath(generation), JsonSerializer.Serialize(state));
    }

    /// <summary>Bytes of generation <paramref name="name"/> on disk; null when it cannot be measured.</summary>
    public long? MeasureBytes(string name)
    {
        try
        {
            return new DirectoryInfo(GenerationPath(name)).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsGenerationName(string name) =>
        name.StartsWith(GenerationPrefix, StringComparison.Ordinal)
        && name.Length < 64
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private string GapsPath(string generation) => System.IO.Path.Combine(Path, generation + GapsSuffix);

    private string MarkerPath(string generation) => System.IO.Path.Combine(Path, generation + MarkerSuffix);

    private static void WriteAtomically(string path, string content)
    {
        string temp = path + TempSuffix;
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(content);
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }

        File.Move(temp, path, overwrite: true);
    }

    private static T? ReadJson<T>(string path)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Retried at the next cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Retried at the next cleanup.
        }
    }
}

/// <summary>The last rebuild, as <c>rebuild.json</c> holds it (SQL Server's clock).</summary>
/// <param name="StartedAt">Start of the last (or running) rebuild.</param>
/// <param name="CompletedAt">End of the last completed rebuild; before <paramref name="StartedAt"/> while one runs or after one failed.</param>
/// <param name="DocumentCount">Documents of the last completed rebuild.</param>
public sealed record RebuildRecord(DateTime? StartedAt, DateTime? CompletedAt, long? DocumentCount);

/// <summary>A generation's feed state, persisted after each commit and refreshed while the feed is idle.</summary>
/// <param name="SafeAt">
/// SQL Server's clock at a moment when the committed change cursor had read every committed change (the feed was caught
/// up): every change the index still lacks was written after this minus the margin, so the change sweep cannot have
/// removed one before this plus the retention minus the margin (<see cref="RetentionRule"/>).
/// </param>
/// <param name="NodeId">The node id the last status row was written under (a process without a pinned id gets a new one).</param>
/// <param name="Gaps">The repair path's open gaps.</param>
public sealed record FeedState(DateTime? SafeAt, string? NodeId, IReadOnlyList<PersistedGap> Gaps);
