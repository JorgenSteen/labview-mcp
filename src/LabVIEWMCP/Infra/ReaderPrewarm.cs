using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace LabVIEWMcp.Infra;

/// <summary>
/// Fills the export cache with the pylabview READER's exports of the shipping examples, in the
/// background after a start - so on the pylabview backend an example an agent opens is already a
/// file copy, not a read.
///
/// WHY NOW, WHEN <see cref="AixmlExportStore"/> ARGUES AGAINST PRE-WARMING. Its argument is NI's
/// converter: 52 minutes of LabVIEW time for the examples tree, ~130 handles leaked per VI, LabVIEW
/// recycled along the way and one VI that killed it. The reader needs no LabVIEW at all: 40 random
/// examples took 48 s as fresh subprocesses (2026-11-07), and a resident worker reads in a fraction
/// of that (<see cref="PythonWorkers"/>). And the reader's entries are keyed on its code's hash, so
/// every reader update empties them - without a warm-up, each update made every example cold again
/// on the next session of every user.
///
/// WHAT IT READS: the example index's VIs (what lvai_example_index answers, so what an agent opens
/// next), each only when it has no NI entry and no entry of the current reader - NI's export is
/// served in preference anyway (<see cref="CachedReader"/>). Never vi.lib (~20 000 VIs, read one
/// at a time when asked).
///
/// WHAT IT COSTS A SESSION: at most <see cref="Parallel"/> reads at once out of the worker pool's
/// four slots, so a tool call never waits behind it; it starts after <see cref="StartDelay"/> so
/// the start-up's own work goes first. A VI the reader failed on is written to the marker and not
/// retried until the reader changes.
///
/// It runs on the pylabview backend only, and <see cref="Variable"/>=0 switches it off. Before it
/// reads, the reader entries of older reader code are deleted (they can never be hit again).
/// </summary>
internal static class ReaderPrewarm
{
    public const string Variable = "LABVIEWMCP_READER_PREWARM";

    /// <summary>Reads at once - half the worker pool, so tool calls always find a slot.</summary>
    public const int Parallel = 2;

    public static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(20);

    /// <summary>Per VI. The examples' slowest reads measured in the censuses stay well below it.</summary>
    private const int ReadTimeoutSeconds = 120;

    /// <summary>Bump when the marker changes shape.</summary>
    private const int MarkerVersion = 1;

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <param name="Stamp">The reader code's hash these failures belong to.</param>
    /// <param name="Failed">VIs the reader could not read, not retried under this stamp.</param>
    internal sealed record Marker(int Version, string Stamp, List<string> Failed, string? FinishedUtc);

    /// <summary>Where the run stands, for pylv_status. Null until a run has begun.</summary>
    internal sealed record Progress(string State, int Targets, int Done, int Read, int AlreadyCached,
                                    int Failed, int StaleRemoved, string? Note);

    private static volatile Progress? _progress;

    public static Progress? Current => _progress;

    public static bool Enabled =>
        Environment.GetEnvironmentVariable(Variable) is not { } v ||
        !(v == "0" || v.Equals("false", StringComparison.OrdinalIgnoreCase) || v.Equals("off", StringComparison.OrdinalIgnoreCase));

    public static string MarkerPath() => Path.Combine(CacheDirectory.Root, "reader-prewarm.json");

    /// <summary>Fire-and-forget from the start-up; every failure is swallowed into the progress note.</summary>
    public static Task RunAsync(ILogger log) =>
        Task.Run(async () =>
        {
            try
            {
                if (!Enabled) { _progress = Skipped($"{Variable} switches it off."); return; }
                var backend = AixmlBackend.ServerDefault().Name;
                if (backend != AixmlBackend.PyLabview)
                {
                    _progress = Skipped($"The server's default backend is {backend}; reader entries would not be served.");
                    return;
                }
                if (AixmlComposer.Locate(out _) is not { } setup || AixmlExportStore.ReaderStamp() is not { } stamp)
                {
                    _progress = Skipped("No pylabview bundle or composer here - nothing to read with.");
                    return;
                }

                var stale = AixmlExportStore.ReapStaleReader(stamp);
                if (stale > 0) log.LogInformation("Removed {Count} reader cache entr(ies) of older reader code.", stale);

                await Task.Delay(StartDelay);
                var targets = Targets(ExampleIndex.Build());
                var summary = await RunCoreAsync(setup, stamp, targets, MarkerPath(), null, stale, default);
                log.LogInformation("Reader pre-warm: {Read} read, {Cached} already cached, {Failed} failed, of {Targets}.",
                                   summary.Read, summary.AlreadyCached, summary.Failed, summary.Targets);
            }
            catch (Exception ex)
            {
                _progress = Skipped("Stopped: " + ex.Message);
            }
        });

    private static Progress Skipped(string why) => new("skipped", 0, 0, 0, 0, 0, 0, why);

    /// <summary>What a run reads: the example index's VIs, each once.</summary>
    internal static List<string> Targets(ExampleIndex.Result index) =>
        index.Examples
            .Select(e => e.Path)
            .Where(p => p.EndsWith(".vi", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// How much of the run's targets the cache covers NOW, read from the files - so pylv_status can
    /// say right after a start whether the cache is warm, before (or without) a run finishing.
    /// </summary>
    /// <param name="State">
    /// <c>warm</c>: nothing left to read; <c>partial</c>: some entries; <c>cold</c>: none;
    /// <c>unknown</c>: no example index yet (the start-up still builds it) or no examples.
    /// </param>
    /// <param name="Cached">Targets with an entry the default backend would serve.</param>
    /// <param name="FromNi">Of those, NI converter entries (served first on either backend).</param>
    /// <param name="FromReader">Of those, entries of the CURRENT reader code (pylabview only).</param>
    /// <param name="Missing">Targets a run would still read.</param>
    /// <param name="Unreadable">Targets the current reader failed on; not retried, not missing.</param>
    /// <param name="AgeSeconds">0 for a count taken for this answer; otherwise how old the count is
    /// (<see cref="CoverageMemo"/> hands out the last one while a slow count still runs).</param>
    internal sealed record Coverage(string State, int Targets, int Cached, int FromNi, int FromReader,
                                    int Missing, int Unreadable, int Percent, long CheckedMs, string? Note,
                                    int AgeSeconds = 0);

    /// <summary>
    /// A coverage count that never holds its caller for longer than a budget: the count runs on
    /// its own thread, the caller waits for it only that long, and past it is handed the last
    /// finished count with its age (or <c>unknown</c> when there is none yet) while the count goes on.
    ///
    /// WHY. The count opens one sidecar file per target, and those files are read COLD after about
    /// ten idle minutes. Measured 2026-11-26 on a warm cache of 1082 targets: 0.3 s for a count
    /// seconds after another, 16.7 s for the first one after LabVIEW had been started, and again
    /// 17 s for each of three builders asking at the same moment ten minutes into a build. From a
    /// separate process the first read of 1100 sidecars took 9.4 s and the next 0.16 s, so it is
    /// the files, not this server. Why they go cold was not found (the on-access virus scan and
    /// the file cache both fit). pylv_status is every agent's first call, so each paid the 17 s.
    ///
    /// WHAT THIS GIVES UP: in the cold case the answer is the previous count, up to
    /// <see cref="Coverage.AgeSeconds"/> old, or <c>unknown</c> on a first call - no longer a
    /// current count after a long wait. A warm count (the usual case) arrives inside the budget
    /// and is current, as before.
    /// </summary>
    internal sealed class CoverageMemo(Func<Coverage> measure, Func<DateTime> clock, TimeSpan budget)
    {
        private readonly object _gate = new();
        private Coverage? _last;
        private DateTime _lastAt;
        private Task? _running;

        /// <summary>The count in flight, if any - a test waits for it.</summary>
        internal Task? Running { get { lock (_gate) return _running; } }

        internal Coverage Get()
        {
            Task running;
            lock (_gate)
            {
                // one count at a time: callers arriving together share it
                running = _running ??= Task.Run(() =>
                {
                    try
                    {
                        var counted = measure();
                        lock (_gate) { _last = counted; _lastAt = clock(); }
                    }
                    finally
                    {
                        lock (_gate) _running = null;
                    }
                });
            }

            string? failure = null;
            try { running.Wait(budget); }
            catch (AggregateException e) { failure = e.InnerException?.Message ?? e.Message; }

            lock (_gate)
            {
                if (running.IsCompletedSuccessfully && _last is { } current) return current;
                var why = failure is null
                    ? $"The count did not finish within {budget.TotalSeconds:0.#} s (the cache's files are " +
                      "read cold after idle minutes) and goes on in the background"
                    : "The count failed: " + failure;
                if (_last is { } old)
                    return old with
                    {
                        AgeSeconds = Math.Max(1, (int)(clock() - _lastAt).TotalSeconds),
                        Note = why + "; this is the previous count, ageSeconds old.",
                    };
                return new Coverage("unknown", 0, 0, 0, 0, 0, 0, 0, 0, why + "; ask again.");
            }
        }
    }

    /// <summary>What pylv_status waits for a count at most; a warm one takes 0.2 to 0.6 s.</summary>
    internal static readonly TimeSpan CoverageBudget = TimeSpan.FromSeconds(2);

    private static readonly CoverageMemo Installed =
        new(MeasureInstalledNow, () => DateTime.UtcNow, CoverageBudget);

    /// <summary>
    /// Counts <paramref name="targets"/> as <see cref="RunCoreAsync"/> would judge them, with no
    /// read: an NI entry, else an entry of the current reader (only when <paramref name="readerCounts"/>,
    /// i.e. on the pylabview backend - grpc never serves one), else a failure the marker of the
    /// current reader records, else missing. A path outside the installations is not a target.
    /// </summary>
    internal static Coverage Measure(IReadOnlyList<string> targets, bool readerCounts, string markerPath,
                                     IReadOnlyList<string>? roots = null)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var stamp = readerCounts ? AixmlExportStore.ReaderStamp() : null;
        var marker = stamp is null ? null : LoadMarker(markerPath);
        var failed = marker is not null && marker.Stamp == stamp
            ? new HashSet<string>(marker.Failed, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        int total = 0, ni = 0, reader = 0, unreadable = 0, missing = 0;
        foreach (var vi in targets)
        {
            if (!AixmlExportStore.IsCacheable(vi, roots)) continue;
            total++;
            if (AixmlExportStore.CachedUtc(vi, AixmlBackend.Grpc) is not null) ni++;
            else if (stamp is not null && AixmlExportStore.CachedUtc(vi, AixmlBackend.PyLabview) is not null) reader++;
            else if (failed.Contains(vi)) unreadable++;
            else missing++;
        }

        var cached = ni + reader;
        var state = total == 0 ? "unknown" : missing == 0 ? "warm" : cached == 0 ? "cold" : "partial";
        var percent = total == 0 ? 0 : (int)Math.Floor(100.0 * (cached + unreadable) / total);
        return new Coverage(state, total, cached, ni, reader, missing, unreadable, percent,
                            watch.ElapsedMilliseconds, total == 0 ? "No example VI to cover." : null);
    }

    /// <summary>
    /// <see cref="Measure"/> over the installed examples for pylv_status. Never scans and never
    /// waits: with the example index not built yet the answer is <c>unknown</c>, and a count
    /// slowed by cold files is not waited for either (<see cref="CoverageMemo"/>).
    /// </summary>
    internal static Coverage MeasureInstalled() => Installed.Get();

    private static Coverage MeasureInstalledNow()
    {
        if (ExampleIndex.TryGetBuilt() is not { } index)
            return new Coverage("unknown", 0, 0, 0, 0, 0, 0, 0, 0,
                                "The example index is not built yet (the start-up builds it in about a minute); ask again.");
        var readerCounts = AixmlBackend.ServerDefault().Name == AixmlBackend.PyLabview;
        return Measure(Targets(index), readerCounts, MarkerPath());
    }

    /// <summary>
    /// The run itself, over <paramref name="targets"/>: each VI not cached for NI nor for the
    /// current reader is read through <see cref="CachedReader"/>, which stores it. A test passes its
    /// own targets, marker and roots.
    /// </summary>
    internal static async Task<Progress> RunCoreAsync(
        AixmlComposer.Setup setup, string stamp, IReadOnlyList<string> targets, string markerPath,
        IReadOnlyList<string>? roots, int staleRemoved, CancellationToken ct)
    {
        var marker = LoadMarker(markerPath);
        var known = marker is not null && marker.Stamp == stamp
            ? new HashSet<string>(marker.Failed, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failed = new List<string>(known);
        var gate = new object();
        int done = 0, read = 0, cached = 0;
        _progress = new Progress("running", targets.Count, 0, 0, 0, failed.Count, staleRemoved, null);

        var scratch = Path.Combine(Path.GetTempPath(), "LabVIEWMCP", "reader-prewarm", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        using var slots = new SemaphoreSlim(Parallel);
        try
        {
            var work = targets.Select(async (vi, i) =>
            {
                await slots.WaitAsync(ct);
                try
                {
                    var outcome = 0;   // 0 failed before (already listed), 1 read, 2 cached, 3 failed
                    if (known.Contains(vi)) { }
                    else if (!AixmlExportStore.IsCacheable(vi, roots)
                        || AixmlExportStore.CachedUtc(vi, AixmlBackend.Grpc) is not null
                        || AixmlExportStore.CachedUtc(vi, AixmlBackend.PyLabview) is not null)
                        outcome = 2;
                    else
                    {
                        try
                        {
                            var o = await CachedReader.ReadAsync(setup, vi, Path.Combine(scratch, $"{i}.xml"),
                                                                 ReadTimeoutSeconds, ct, roots: roots);
                            outcome = o.Result.Written && o.Stored ? 1 : o.Result.Written ? 2 : 3;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            outcome = 3;
                        }
                        try { File.Delete(Path.Combine(scratch, $"{i}.xml")); } catch { /* scratch */ }
                    }
                    lock (gate)
                    {
                        done++;
                        if (outcome == 1) read++;
                        else if (outcome == 2) cached++;
                        else if (outcome == 3) failed.Add(vi);
                        _progress = new Progress("running", targets.Count, done, read, cached, failed.Count, staleRemoved, null);
                        // a killed server keeps what it learned: every 25 VIs the marker is written
                        if (done % 25 == 0) SaveMarker(markerPath, new Marker(MarkerVersion, stamp, [.. failed], null));
                    }
                }
                finally
                {
                    slots.Release();
                }
            });
            await Task.WhenAll(work);
        }
        finally
        {
            try { Directory.Delete(scratch, recursive: true); } catch { /* scratch */ }
        }

        SaveMarker(markerPath, new Marker(MarkerVersion, stamp, failed, DateTime.UtcNow.ToString("O")));
        return _progress = new Progress("finished", targets.Count, done, read, cached, failed.Count, staleRemoved, null);
    }

    internal static Marker? LoadMarker(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var m = JsonSerializer.Deserialize<Marker>(File.ReadAllText(path), Options);
            return m is not null && m.Version == MarkerVersion ? m : null;
        }
        catch { return null; }
    }

    private static void SaveMarker(string path, Marker marker)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(marker, Options));
            File.Move(tmp, path, overwrite: true);
        }
        catch { /* the marker only saves retries */ }
    }
}
