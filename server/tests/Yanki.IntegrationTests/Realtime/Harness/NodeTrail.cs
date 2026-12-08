using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Hosting;
using Yanki.Server.Logging;

namespace Yanki.Testing;

/// <summary>
/// The log lines of every product node a test starts, appended to the test's own output when, and only when, the test
/// fails: the result file the CI job already uploads then carries what each node said, without any test asking for it.
/// </summary>
/// <remarks>
/// <para>
/// How a node is found: every host built in the test process announces itself on the hosting diagnostic listener
/// (<c>HostBuilding</c>, then <c>HostBuilt</c>; the same events <c>WebApplicationFactory</c> uses). At <c>HostBuilding</c>
/// a node of the product (one that binds <see cref="LoggingOptions"/>) gets a <see cref="FileNode"/> singleton, resolved
/// at <c>HostBuilt</c>: it notes the node's log folder and id, and the length of each log file already there. Any other
/// host (plain Microsoft logging, no log file: the mesh, realtime and sign-in harnesses) gets a <see cref="MemoryNode"/>
/// among its logger providers, which keeps its warnings and above in memory. Which test a node belongs to comes from the
/// scope that <see cref="NodeTrailFramework"/> opens for each test collection, test class and test (an async-local value
/// that flows into the test's constructor, body, disposal and fixtures); a node still running when its test ends (a class
/// fixture's factory builds its host inside the first test) passes to the class's scope.
/// </para>
/// <para>
/// When the node's service provider is disposed (the host's disposal, before the test deletes the node's folder), the
/// singleton reads the node's lines into its scope's memory. When the test fails, the framework appends the lines of
/// the test's disposed nodes, and of every node of the test, its class and its collection still running (fixtures), to
/// the test's output. When the test passes, the scope is dropped: nothing is written anywhere.
/// </para>
/// <para>
/// Bounds and guard (the same as <c>NodeLogTrail</c>): of each message template only the first three lines are kept and the
/// rest counted in one line at the end (a peer that redials twice a second must not push the line naming the cause out);
/// of what is kept, the last <see cref="MaxLinesPerNode"/> lines of each node, each cut at <see cref="MaxLineChars"/>
/// characters; only lines carrying the node's own id (a folder may be shared by several nodes of the process); a line
/// that names a credential (<see cref="LooksSecret"/>) is dropped, never written.
/// </para>
/// </remarks>
internal static class NodeTrail
{
    /// <summary>Lines kept per node (the last ones: the failure is at the end).</summary>
    public const int MaxLinesPerNode = 200;

    /// <summary>Characters kept per line (an exception's stack can be long).</summary>
    public const int MaxLineChars = 4000;

    private const string HostingListenerName = "Microsoft.Extensions.Hosting";

    private static readonly AsyncLocal<Scope?> CurrentScope = new();
    private static int _listening;

    /// <summary>The scope of the code running now: a test, a test class or a test collection (null outside a run).</summary>
    internal static Scope? Current => CurrentScope.Value;

    /// <summary>Starts watching the hosts the process builds (once per process; later calls do nothing).</summary>
    public static void Listen()
    {
        if (Interlocked.Exchange(ref _listening, 1) == 0)
        {
            DiagnosticListener.AllListeners.Subscribe(new ListenerObserver());
        }
    }

    /// <summary>Opens a scope of <paramref name="kind"/> inside the current one, for the code that follows in this flow.</summary>
    internal static Scope Enter(string kind)
    {
        var scope = new Scope(kind, CurrentScope.Value);
        CurrentScope.Value = scope;
        return scope;
    }

    /// <summary>Closes the current scope if it is of <paramref name="kind"/>.</summary>
    internal static void Leave(string kind)
    {
        Scope? scope = CurrentScope.Value;
        if (scope is not null && string.Equals(scope.Kind, kind, StringComparison.Ordinal))
        {
            // A node still running outlives its scope: a class fixture's WebApplicationFactory builds its host on first use,
            // inside the first test. It belongs to the enclosing scope from now on, so a later test that fails shows it.
            scope.HandOver();
            CurrentScope.Value = scope.Parent;
        }
    }

    /// <summary>
    /// Watches a node of another process (a <c>yanki.exe</c> a test starts) whose log folder is
    /// <paramref name="directory"/>, in the current scope: its lines carrying <paramref name="nodeId"/> are read like an
    /// in-process node's. The caller disposes the returned node once the process ended and before it removes the folder;
    /// null outside a test run.
    /// </summary>
    internal static IDisposable? Watch(string nodeId, string directory)
    {
        if (CurrentScope.Value is not { } scope)
        {
            return null;
        }

        var node = new FileNode(Path.GetFullPath(directory), nodeId, Lengths(directory));
        scope.Add(node);
        return node;
    }

    /// <summary>
    /// The lines a failing test's output gets: the current scope's nodes, then those of the enclosing class and collection
    /// still running. Empty when no node of the product was involved.
    /// </summary>
    internal static List<string> Describe()
    {
        var lines = new List<string>();
        for (Scope? scope = CurrentScope.Value; scope is not null; scope = scope.Parent)
        {
            scope.CollectInto(lines);
        }

        return lines;
    }

    /// <summary>
    /// The last lines of the log files in <paramref name="directory"/> under a header naming <paramref name="name"/>: only
    /// lines carrying <paramref name="nodeId"/> when it is given, each file read from its offset in
    /// <paramref name="offsets"/> (from its start when absent), secret-looking lines dropped. Never throws for a missing
    /// folder or an unreadable file: it says so in a line.
    /// </summary>
    internal static List<string> ReadLines(
        string name, string directory, string? nodeId = null, IReadOnlyDictionary<string, long>? offsets = null)
    {
        var lines = new List<string>();
        if (!Directory.Exists(directory))
        {
            lines.Add($"--- {name}: no log folder ---");
            return lines;
        }

        string? marker = nodeId is null ? null : "\"NodeId\":" + JsonSerializer.Serialize(nodeId);
        var tail = new Queue<string>(MaxLinesPerNode);
        var repeats = new Repeats();
        int total = 0;
        int dropped = 0;
        string[] files;
        try
        {
            files = [.. Directory.GetFiles(directory, "*.log").Order(StringComparer.Ordinal)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lines.Add($"--- {name}: log folder not readable ({ex.GetType().Name}) ---");
            return lines;
        }

        foreach (string file in files)
        {
            try
            {
                // The node may still run: its sink holds the file open for writing (and another node's may too).
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long start = offsets is not null && offsets.TryGetValue(file, out long offset) && offset <= stream.Length ? offset : 0;
                stream.Seek(start, SeekOrigin.Begin);
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line)
                {
                    if (marker is not null && !line.Contains(marker, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (LooksSecret(line))
                    {
                        dropped++;
                        continue;
                    }

                    total++;
                    if (!repeats.Admit(TemplateOf(line)))
                    {
                        continue;
                    }

                    if (tail.Count == MaxLinesPerNode)
                    {
                        tail.Dequeue();
                    }

                    tail.Enqueue(Cut(line));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lines.Add($"{name}: a log file not readable ({ex.GetType().Name})");
            }
        }

        lines.Insert(0, Header(name, tail.Count, total, "log lines", repeats, dropped));
        lines.AddRange(tail.Select(line => name + ": " + line));
        repeats.Summarize(name, lines);
        return lines;
    }

    /// <summary>
    /// The message template of a node's compact JSON line (<c>@mt</c>), or the line itself when it has none: lines of one
    /// template count as repeats of each other.
    /// </summary>
    private static string TemplateOf(string line)
    {
        if (!line.Contains("\"@mt\":", StringComparison.Ordinal))
        {
            return line;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(line);
            return document.RootElement.TryGetProperty("@mt", out JsonElement template) && template.GetString() is { } text
                ? text
                : line;
        }
        catch (JsonException)
        {
            return line;
        }
    }

    private static string Cut(string line) =>
        line.Length > MaxLineChars ? string.Concat(line.AsSpan(0, MaxLineChars), "...") : line;

    private static string Header(string name, int kept, int total, string what, Repeats repeats, int dropped) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"--- {name}: the last {kept} of {total} {what}{(repeats.Suppressed > 0 ? $"; {repeats.Suppressed} repeats beyond the first {Repeats.MaxLinesPerTemplate} of their template counted at the end" : string.Empty)}{(dropped > 0 ? $"; {dropped} dropped as possibly secret" : string.Empty)} ---");

    /// <summary>
    /// The first <see cref="MaxLinesPerTemplate"/> lines of each message template are kept, the rest only counted: a refused
    /// peer redials twice a second, and its line must not push the one that names the cause out of the kept tail.
    /// </summary>
    private sealed class Repeats
    {
        /// <summary>Lines kept per message template.</summary>
        public const int MaxLinesPerTemplate = 3;

        /// <summary>Templates followed per node; past it a new template's lines are all kept (the tail still bounds them).</summary>
        private const int MaxTemplates = 1000;

        private readonly Dictionary<string, int> _seen = new(StringComparer.Ordinal);

        /// <summary>Lines counted, not kept.</summary>
        public int Suppressed { get; private set; }

        /// <summary>Counts a line of <paramref name="template"/>; true when it is to be kept.</summary>
        public bool Admit(string template)
        {
            if (!_seen.TryGetValue(template, out int count))
            {
                if (_seen.Count < MaxTemplates)
                {
                    _seen[template] = 1;
                }

                return true;
            }

            _seen[template] = ++count;
            if (count <= MaxLinesPerTemplate)
            {
                return true;
            }

            Suppressed++;
            return false;
        }

        /// <summary>One line per template that repeated beyond the kept ones, saying how many more there were.</summary>
        public void Summarize(string name, List<string> lines)
        {
            foreach ((string template, int count) in _seen)
            {
                if (count > MaxLinesPerTemplate && !LooksSecret(template))
                {
                    lines.Add(string.Create(
                        CultureInfo.InvariantCulture,
                        $"{name}: {count - MaxLinesPerTemplate} more of \"{Cut(template)}\""));
                }
            }
        }
    }

    /// <summary>
    /// A line that names a credential or carries a connection string (a key of SQL Server's connection strings followed
    /// by its value), a token in query or form shape, or a credential as a structured property of a JSON line: never
    /// written, whatever wrote it (plain Microsoft logging of the sign-in and OIDC hosts included).
    /// </summary>
    internal static bool LooksSecret(string line) =>
        SecretMarkers.Any(marker => line.Contains(marker, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] SecretMarkers =
    [
        "Password=", "Pwd=", "Bearer ",
        "Data Source=", "Server=", "Initial Catalog=", "Database=", "Integrated Security=", "User ID=", "UID=",
        "access_token=", "id_token=", "refresh_token=", "client_secret=",
        "\"Password\":", "\"ConnectionString\":",
    ];

    /// <summary>The lengths of the log files in <paramref name="directory"/> now (empty when it cannot be read).</summary>
    private static Dictionary<string, long> Lengths(string directory)
    {
        var lengths = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (Directory.Exists(directory))
            {
                foreach (string file in Directory.GetFiles(directory, "*.log"))
                {
                    lengths[file] = new FileInfo(file).Length;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Read from the start then; the node id still keeps other nodes' lines out.
        }

        return lengths;
    }

    /// <summary>A test collection, a test class or a test, and the nodes started while it ran.</summary>
    internal sealed class Scope(string kind, Scope? parent)
    {
        /// <summary>One lock for every scope's lists: a node moves between scopes, and the lists are short.</summary>
        private static readonly Lock Gate = new();

        private readonly List<TrackedNode> _running = [];
        private readonly List<string> _kept = [];

        public string Kind { get; } = kind;

        public Scope? Parent { get; } = parent;

        public void Add(TrackedNode node)
        {
            lock (Gate)
            {
                node.Owner = this;
                _running.Add(node);
            }
        }

        /// <summary>Keeps the lines of a node that ended, in the scope that owns it now.</summary>
        public static void Keep(TrackedNode node, List<string> lines)
        {
            lock (Gate)
            {
                Scope owner = node.Owner!;
                owner._running.Remove(node);
                owner._kept.AddRange(lines);
            }
        }

        /// <summary>Gives the nodes still running to the enclosing scope (nothing when there is none).</summary>
        public void HandOver()
        {
            lock (Gate)
            {
                if (Parent is null)
                {
                    return;
                }

                foreach (TrackedNode node in _running)
                {
                    node.Owner = Parent;
                    Parent._running.Add(node);
                }

                _running.Clear();
            }
        }

        public void CollectInto(List<string> lines)
        {
            TrackedNode[] running;
            lock (Gate)
            {
                lines.AddRange(_kept);
                running = [.. _running];
            }

            foreach (TrackedNode node in running)
            {
                lines.AddRange(node.Read("running"));
            }
        }
    }

    /// <summary>
    /// A node a scope watches: a singleton of the node's own container, so the container's disposal (the host's) keeps the
    /// node's lines in the scope's memory before the test removes the node's folder.
    /// </summary>
    internal abstract class TrackedNode : IDisposable
    {
        private int _disposed;

        /// <summary>The scope the node belongs to now (set by <see cref="Scope.Add"/>, moved by <see cref="Scope.HandOver"/>).</summary>
        public Scope? Owner { get; set; }

        /// <summary>The node's lines now, under a header that says <paramref name="state"/>.</summary>
        public abstract List<string> Read(string state);

        public void Dispose()
        {
            if (Owner is not null && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Scope.Keep(this, Read("disposed"));
            }
        }

        /// <summary>The header's words for the scope the node belongs to.</summary>
        protected string Where => Owner?.Kind ?? "no scope";
    }

    /// <summary>
    /// A node of the product (it binds <see cref="LoggingOptions"/>): its own Serilog file in its log folder, read from where
    /// the node began, lines of its own node id only.
    /// </summary>
    internal sealed class FileNode : TrackedNode
    {
        private readonly string _directory;
        private readonly string? _nodeId;
        private readonly Dictionary<string, long> _offsets;

        public FileNode(string directory, string? nodeId, Dictionary<string, long> offsets)
        {
            _directory = directory;
            _nodeId = nodeId;
            _offsets = offsets;
        }

        public override List<string> Read(string state) =>
            ReadLines($"node {_nodeId ?? "(no id)"} ({Where}, {state})", _directory, _nodeId, _offsets);

        /// <summary>
        /// Tracks the node of <paramref name="services"/> in <paramref name="scope"/> when it is one of the product; null
        /// (nothing tracked) otherwise.
        /// </summary>
        public static FileNode? Create(Scope scope, IServiceProvider services, string? plannedDirectory, Dictionary<string, long> plannedOffsets)
        {
            if (services.GetService<IOptions<LoggingOptions>>() is not { } logging)
            {
                return null;
            }

            string directory;
            string? nodeId;
            try
            {
                directory = YankiLogging.ExpandDirectory(logging.Value.Directory);
                nodeId = services.GetService<INodeInfo>()?.NodeId;
            }
            catch (Exception ex) when (ex is OptionsValidationException or ArgumentException or IOException or NotSupportedException)
            {
                // A node whose options do not bind fails its own start; there is nothing to watch.
                return null;
            }

            // The machine's own folder (%ProgramData%\Yanki\logs) is an installed node's, never a test's: not read.
            if (string.Equals(directory, YankiLogging.ExpandDirectory(LoggingOptions.DefaultDirectory), StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            Dictionary<string, long> offsets = string.Equals(directory, plannedDirectory, StringComparison.OrdinalIgnoreCase)
                ? plannedOffsets
                : [];
            var node = new FileNode(directory, nodeId, offsets);
            scope.Add(node);
            return node;
        }
    }

    /// <summary>The <see cref="FileNode"/> of a container, or nothing (a host of another kind).</summary>
    internal sealed class FileNodeHolder(FileNode? node) : IDisposable
    {
        public FileNode? Node { get; } = node;

        public void Dispose() => Node?.Dispose();
    }

    /// <summary>
    /// A host composed with plain Microsoft logging (a mesh, search or realtime harness node, a sign-in host): no log file,
    /// so the warnings and above it logs are kept in memory, the last <see cref="MaxLinesPerNode"/> (with the same cap per
    /// template as a file's lines: category and message template, else event id). A node of the product
    /// never uses it (its Serilog logger factory takes no providers from the container).
    /// </summary>
    internal sealed class MemoryNode : TrackedNode, ILoggerProvider
    {
        private static int _sequence;
        private readonly string _name;
        private readonly Queue<string> _lines = new(MaxLinesPerNode);
        private readonly TimeProvider _time;
        private readonly Repeats _repeats = new();
        private int _total;
        private int _dropped;

        public MemoryNode(Scope scope, string name, TimeProvider time)
        {
            _name = string.Create(CultureInfo.InvariantCulture, $"host {name} #{Interlocked.Increment(ref _sequence)}");
            _time = time;
            scope.Add(this);
        }

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public override List<string> Read(string state)
        {
            var lines = new List<string>();
            lock (_lines)
            {
                lines.Add(Header($"{_name} ({Where}, {state})", _lines.Count, _total, "warnings and above", _repeats, _dropped));
                lines.AddRange(_lines.Select(line => _name + ": " + line));
                _repeats.Summarize(_name, lines);
            }

            return lines;
        }

        private void Add(string template, bool secret, string line)
        {
            lock (_lines)
            {
                if (secret || LooksSecret(line))
                {
                    _dropped++;
                    return;
                }

                _total++;
                if (!_repeats.Admit(template))
                {
                    return;
                }

                if (_lines.Count == MaxLinesPerNode)
                {
                    _lines.Dequeue();
                }

                _lines.Enqueue(Cut(line));
            }
        }

        private sealed class Logger(MemoryNode node, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning && logLevel != LogLevel.None;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(logLevel))
                {
                    return;
                }

                string message = formatter(state, exception);

                // The template a structured call carries ({OriginalFormat}), else the event id, else the message: with the
                // category, what makes two lines repeats of each other.
                var values = state as IReadOnlyList<KeyValuePair<string, object?>>;
                string template = values?.FirstOrDefault(static pair => pair.Key == "{OriginalFormat}").Value is string format
                    ? format
                    : eventId.Id != 0 ? eventId.Id.ToString(CultureInfo.InvariantCulture) : message;

                // A credential passed as a structured property ({Password}) is rendered as its bare value: the property's
                // name is judged as a JSON file line's would be.
                bool secretProperty = values?.Any(static pair => LooksSecret("\"" + pair.Key + "\":")) == true;
                node.Add(category + " " + template, secretProperty, string.Create(
                    CultureInfo.InvariantCulture,
                    $"{node._time.GetUtcNow():HH:mm:ss.fff} {logLevel} [{category}] {eventId.Id}: {message}{(exception is null ? string.Empty : " | " + exception.GetType().Name + ": " + exception.Message)}"));
            }
        }
    }

    private sealed class ListenerObserver : IObserver<DiagnosticListener>
    {
        public void OnNext(DiagnosticListener value)
        {
            if (string.Equals(value.Name, HostingListenerName, StringComparison.Ordinal))
            {
                value.Subscribe(new HostingObserver());
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }
    }

    private sealed class HostingObserver : IObserver<KeyValuePair<string, object?>>
    {
        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (CurrentScope.Value is not { } scope)
            {
                return;
            }

            switch (value.Key)
            {
                case "HostBuilding" when value.Value is IHostBuilder builder:
                    // A HostApplicationBuilder (WebApplication's) announces itself through its IHostBuilder adapter, whose
                    // service callbacks it applies right after this event; a classic HostBuilder runs them in its Build.
                    builder.ConfigureServices((context, services) => Register(scope, context, services));
                    break;

                case "HostBuilt" when value.Value is IHost host:
                    // Resolved now, so the container disposes it (and reads the node's lines) when the host is disposed.
                    _ = host.Services.GetService<FileNodeHolder>();
                    break;
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        private static void Register(Scope scope, HostBuilderContext context, IServiceCollection services)
        {
            // A node of the product binds the logging section (its Serilog file); IOptions<LoggingOptions> alone would
            // resolve in any host, with the default folder, so the binding is what tells.
            if (services.Any(static d => d.ServiceType == typeof(IConfigureOptions<LoggingOptions>)))
            {
                // The folder as configured now, and the files already in it: a folder shared by several nodes (the
                // WebApplicationFactory hosts share one) is read from where this node began.
                string? planned = Planned(context.Configuration["Yanki:Logging:Directory"]);
                Dictionary<string, long> offsets = planned is null ? [] : Lengths(planned);
                services.AddSingleton(provider => new FileNodeHolder(FileNode.Create(scope, provider, planned, offsets)));
                return;
            }

            // Any other host: its warnings and above, kept in memory by a logger provider. Named by a node id given as an
            // instance (the mesh harness does), else by the application.
            string name = services.LastOrDefault(static d => d.ServiceType == typeof(INodeInfo))?.ImplementationInstance is INodeInfo info
                ? info.NodeId
                : context.HostingEnvironment.ApplicationName;
            services.AddSingleton<ILoggerProvider>(_ => new MemoryNode(scope, name, TimeProvider.System));
        }

        private static string? Planned(string? configured)
        {
            try
            {
                return YankiLogging.ExpandDirectory(string.IsNullOrWhiteSpace(configured) ? LoggingOptions.DefaultDirectory : configured);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
            {
                return null;
            }
        }
    }
}
