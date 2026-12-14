namespace Meridian.Strategies.Live;

/// <summary>Host-tunable options for the live trading engine.</summary>
public sealed class LiveTradingEngineOptions
{
    public const string SectionKey = "Execution:LiveTradingEngine";

    /// <summary>
    /// Master switch for the engine. When disabled, promoted runs are recorded but never
    /// activated (the pre-engine behaviour).
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Safety switch for real-money runs. Paper runs always may activate; live runs
    /// additionally require this flag and <c>BrokerageConfiguration.LiveExecutionEnabled</c>.
    /// Default false keeps the platform paper-first.
    /// </summary>
    public bool AllowLiveRuns { get; set; }

    /// <summary>
    /// Fallback trading universe for runs whose parameter set does not carry a
    /// <c>symbols</c>/<c>symbol</c> entry.
    /// </summary>
    public string[] DefaultSymbols { get; set; } = [];

    /// <summary>Capacity of each session's pending fill-report queue.</summary>
    public int FillReportQueueCapacity { get; set; } = 1024;

    /// <summary>
    /// How long an operator or lifecycle stop, or a session that finishes on its own (its feed
    /// ended or the run failed), waits for fills the order manager has already accepted to be
    /// admitted for the run's session before it closes report admission. Fills still in flight at
    /// the deadline are accounted as undeliverable and fail the run. Host shutdown suspends runs
    /// and does not wait.
    /// </summary>
    public TimeSpan StopFillDrainTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Directory holding user-authored strategy plugin assemblies. When set, promoted runs whose
    /// parameter set names a <c>pluginAssembly</c> are resolved from this directory and adapted
    /// into live execution; when null (the default) plugin-backed strategies stay disabled.
    /// </summary>
    public string? StrategyPluginDirectory { get; set; }
}
