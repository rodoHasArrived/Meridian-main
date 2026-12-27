using System.Globalization;
using System.Text;

namespace Meridian.LifecycleSupervisor;

/// <summary>
/// Supervisor counters published as a Prometheus textfile.
/// </summary>
/// <remarks>
/// The supervisor has no HTTP listener and exits when the host crashes, so a scrape endpoint would
/// be gone exactly when it matters. It writes a <c>.prom</c> file instead, which the textfile
/// collector of windows_exporter serves. The file is also the durable state: each supervisor
/// process continues from the totals already in it, so a crash loop that spans several supervisor
/// processes still adds up. Every counter is written from the first session on, including zeros,
/// because <c>increase()</c> cannot see a series whose first sample is already 1.
/// </remarks>
internal sealed class LifecycleSupervisorMetrics
{
    private const int WriteAttempts = 3;

    private readonly string _path;
    private readonly Action<string> _log;
    private readonly List<Counter> _counters = [];

    public LifecycleSupervisorMetrics(string path, Action<string> log)
    {
        _path = path;
        _log = log;
        SessionStarts = CreateCounter("mdc_supervisor_session_starts_total", "Host sessions the lifecycle supervisor began starting");
        UnexpectedHostExits = CreateCounter("mdc_supervisor_host_unexpected_exits_total", "Host processes that exited without a requested shutdown or restart");
        ForcedHostKills = CreateCounter("mdc_supervisor_host_forced_kills_total", "Host processes killed after missing the shutdown deadline");
        ForcedDatabaseStops = CreateCounter("mdc_supervisor_database_forced_stops_total", "Dedicated PostgreSQL processes killed after pg_ctl stop failed");
        Load();
    }

    public Counter SessionStarts { get; }
    public Counter UnexpectedHostExits { get; }
    public Counter ForcedHostKills { get; }
    public Counter ForcedDatabaseStops { get; }

    /// <summary>
    /// Adds one to each counter and publishes the file. Never throws: metrics must not affect the
    /// session they describe. Totals that could not be written go out with the next write.
    /// </summary>
    public void Increment(params ReadOnlySpan<Counter> counters)
    {
        foreach (var counter in counters)
            counter.Value++;

        var text = new StringBuilder();
        foreach (var counter in _counters)
        {
            text.Append("# HELP ").Append(counter.Name).Append(' ').Append(counter.Help).Append('\n')
                .Append("# TYPE ").Append(counter.Name).Append(" counter\n")
                .Append(counter.Name).Append(' ')
                .Append(counter.Value.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        var bytes = Encoding.UTF8.GetBytes(text.ToString());
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                AtomicJsonFile.Write(_path, bytes);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Windows refuses to replace a file while the collector has it open.
                if (attempt == WriteAttempts)
                {
                    _log($"Supervisor metrics could not be written ({ex.GetType().Name}): {ex.Message}");
                    return;
                }
                Thread.Sleep(50);
            }
        }
    }

    // validate-observability-contract.py finds exported series by this CreateCounter("mdc_...") form.
    private Counter CreateCounter(string name, string help)
    {
        var counter = new Counter(name, help);
        _counters.Add(counter);
        return counter;
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path))
                return;
            foreach (var line in File.ReadLines(_path))
            {
                var parts = line.Split(' ');
                if (parts.Length == 2 &&
                    _counters.Find(counter => counter.Name == parts[0]) is { } known &&
                    long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                    known.Value = value;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Restarting from zero reads as an ordinary counter reset to Prometheus.
            _log($"Supervisor metrics restarted from zero because the previous totals were unreadable ({ex.GetType().Name}).");
        }
    }

    internal sealed class Counter(string name, string help)
    {
        public string Name { get; } = name;
        public string Help { get; } = help;
        public long Value { get; set; }
    }
}
