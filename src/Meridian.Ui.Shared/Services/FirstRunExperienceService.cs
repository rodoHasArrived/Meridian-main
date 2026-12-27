using System.Text.Json;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Archival;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Owns durable first-run, starter-workspace, sample-pack, and activation evidence.
/// UI clients consume this governed state instead of defining onboarding policy locally.
/// </summary>
/// <param name="effectiveDataRoot">
/// The directory the running host's storage was composed with. First-run state is kept there, so a
/// saved but not yet applied DataRoot change does not make onboarding look incomplete before the
/// host restarts. When <see langword="null"/> or empty, the saved setting is used.
/// </param>
/// <param name="sampleHoldingsLoaded">
/// Whether this host's paper book was opened with the sample holdings. Only then may setup say that
/// the Portfolio desk shows them.
/// </param>
public sealed class FirstRunExperienceService(
    ConfigStore configStore,
    DemoTenantProvisioner? demoTenantProvisioner = null,
    Func<string?>? effectiveDataRoot = null,
    Func<bool>? sampleHoldingsLoaded = null)
{
    public const string SamplePackVersion = "2026.1";

    /// <summary>
    /// The one outcome no caller may report as done. It is recorded only by
    /// <see cref="RecordFirstSyncAsync"/>, from a sync the host retained.
    /// </summary>
    public const string FirstSyncOutcomeKey = "first-sync";
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static readonly StarterWorkspaceDto[] StarterKits =
    [
        new("personal-portfolio", "Personal Portfolio Desk", "monitor-investments", "Track holdings, watchlists, and portfolio changes.", "/portfolio"),
        new("fund-operations", "Fund Operations Desk", "operate-fund", "Run daily controls, approvals, and operational evidence.", "/accounting/operations-continuity"),
        new("accounting-reconciliation", "Accounting and Reconciliation Desk", "reconcile-accounts", "Import statements, investigate breaks, and close with evidence.", "/accounting/statement-import"),
        new("strategy-research", "Strategy Research Desk", "research-strategies", "Research, backtest, and paper-trade governed strategies.", "/strategy"),
        new("market-data", "Market Data Desk", "collect-market-data", "Connect, validate, and monitor trusted market data.", "/data")
    ];

    private static readonly (string Key, string Label, string Action, string Route)[] OutcomeCatalog =
    [
        ("workspace-opened", "Open or create a workspace", "Open workspace", "/portfolio"),
        ("data-imported", "Import sample or real data", "Import data", "/accounting/statement-import"),
        (FirstSyncOutcomeKey, "Connect an account or data source and finish a first sync", "Open connections", "/settings/providers"),
        ("validation-resolved", "Resolve one validation issue", "Review breaks", "/accounting/reconciliation/match"),
        ("report-run", "Run one report", "Run report", "/reporting/run"),
        ("result-saved", "Save or export one useful result", "Review results", "/reporting/library")
    ];

    public async Task<FirstRunStatusDto> GetAsync(string username, CancellationToken ct = default)
    {
        var state = await ReadAsync(username, ct).ConfigureAwait(false);
        return ToDto(state);
    }

    public async Task<FirstRunStatusDto> CompleteAsync(
        string username,
        CompleteFirstRunRequestDto request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var kit = StarterKits.FirstOrDefault(item => item.Id.Equals(request.StarterKitId, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("Choose a supported starter workspace.", nameof(request));

        var dataChoice = NormalizeDataChoice(request.DataChoice);
        var useSample = request.UseSampleData || dataChoice == "sample";
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var previous = await ReadAsync(username, ct).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            var provisioning = useSample && demoTenantProvisioner is not null
                ? await demoTenantProvisioner.ProvisionAsync(ct).ConfigureAwait(false)
                : null;

            var outcomes = new Dictionary<string, DateTimeOffset>(previous.CompletedOutcomes, StringComparer.OrdinalIgnoreCase);
            outcomes.TryAdd("workspace-opened", now);
            if (provisioning is { ReconciliationLoaded: true } or { StrategyRunLoaded: true }
                or { FundAccountLoaded: true } or { PortfolioPositionsLoaded: true }
                or { JournalDraftsSeeded: > 0 } or { ReportPackLoaded: true }
                or { ReconciliationBreaksSeeded: > 0 })
            {
                outcomes.TryAdd("data-imported", now);
            }

            var state = new FirstRunState(
                true,
                string.IsNullOrWhiteSpace(request.Goal) ? kit.Goal : request.Goal.Trim(),
                kit.Id,
                dataChoice,
                useSample,
                useSample ? "sample" : "primary",
                outcomes,
                previous.CompletedAtUtc ?? now,
                ReconciliationLoaded: provisioning?.ReconciliationLoaded == true,
                StrategyLoaded: provisioning?.StrategyRunLoaded == true,
                HasProvisioningEvidence: true,
                TracksFirstSync: TracksFirstSync(previous));

            if (useSample)
            {
                await ProvisionSamplePackAsync(username, provisioning, ct).ConfigureAwait(false);
            }
            await WriteAsync(username, state, ct).ConfigureAwait(false);
            return ToDto(state);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<FirstRunStatusDto> CompleteOutcomeAsync(string username, string key, CancellationToken ct = default)
    {
        if (!OutcomeCatalog.Any(item => item.Key.Equals(key, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("Unknown activation outcome.", nameof(key));
        }

        if (key.Equals(FirstSyncOutcomeKey, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("A first sync is recorded only when a sync finishes.", nameof(key));
        }

        return await RecordOutcomeAsync(username, key.ToLowerInvariant(), DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// True when the checklist shows the first sync as still to do, so the caller should look for a
    /// finished one. A sample workspace never does: its records did not come from a connection.
    /// </summary>
    public static bool AwaitsFirstSync(FirstRunStatusDto status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return status.IsComplete && !status.Workspace.IsSample
            && status.Outcomes.Any(static item => item.Key == FirstSyncOutcomeKey && !item.IsComplete);
    }

    /// <summary>Records the first sync at the time the source reported, from evidence the host retained.</summary>
    public Task<FirstRunStatusDto> RecordFirstSyncAsync(string username, DateTimeOffset syncedAt, CancellationToken ct = default) =>
        RecordOutcomeAsync(username, FirstSyncOutcomeKey, syncedAt, ct);

    private async Task<FirstRunStatusDto> RecordOutcomeAsync(string username, string key, DateTimeOffset completedAt, CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = await ReadAsync(username, ct).ConfigureAwait(false);
            var outcomes = new Dictionary<string, DateTimeOffset>(state.CompletedOutcomes, StringComparer.OrdinalIgnoreCase);
            if (outcomes.TryAdd(key, completedAt))
            {
                state = state with { CompletedOutcomes = outcomes, TracksFirstSync = TracksFirstSync(state) };
                await WriteAsync(username, state, ct).ConfigureAwait(false);
            }
            return ToDto(state);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// Whether the first sync belongs on this checklist. A checklist finished before the step
    /// existed stays finished: the step is added only to one that still had something to do.
    /// </summary>
    private static bool TracksFirstSync(FirstRunState state) =>
        state.TracksFirstSync
        || OutcomeCatalog.Any(item => item.Key != FirstSyncOutcomeKey && !state.CompletedOutcomes.ContainsKey(item.Key));

    private FirstRunStatusDto ToDto(FirstRunState state)
    {
        var sample = state.IsSample;
        var workspace = new WorkspaceModeDto(
            state.WorkspaceId,
            sample ? "Meridian Sample Workspace" : "Meridian Workspace",
            sample,
            sample ? "SAMPLE · PAPER" : "LOCAL",
            sample ? "Sample data only. No live trading or production accounting." : "Local workspace data.",
            sample ? SamplePackVersion : string.Empty);
        var offersFirstSync = state.CompletedOutcomes.ContainsKey(FirstSyncOutcomeKey) || (!sample && TracksFirstSync(state));
        var outcomes = OutcomeCatalog.Where(item => item.Key != FirstSyncOutcomeKey || offersFirstSync).Select(item =>
        {
            state.CompletedOutcomes.TryGetValue(item.Key, out var completedAt);
            return new ActivationOutcomeDto(item.Key, item.Label, item.Action, item.Route, completedAt != default, completedAt == default ? null : completedAt);
        }).ToArray();
        var kit = StarterKits.FirstOrDefault(item => item.Id == state.StarterKitId);
        var recommendations = BuildRecommendations(state.DataChoice, kit?.DefaultRoute ?? "/portfolio", sample);
        var sampleWorkspace = sample
            ? DemoTenantBlueprint.BuildSampleWorkspace(
                state.HasProvisioningEvidence && state.ReconciliationLoaded == true,
                state.HasProvisioningEvidence && state.StrategyLoaded == true,
                sampleHoldingsLoaded?.Invoke() == true)
            : null;
        return new FirstRunStatusDto(state.IsComplete, state.Goal, state.StarterKitId, state.DataChoice, workspace, StarterKits, outcomes, recommendations, sampleWorkspace);
    }

    /// <summary>
    /// Turns the starting-data choice the user made during setup into the next steps the Ready
    /// screen offers. Setup promises "Meridian will guide the next step" for the upload and
    /// provider choices, so those choices lead the list with the surface that actually completes
    /// them rather than with a desk that is still empty.
    /// </summary>
    private static IReadOnlyList<RecommendedActionDto> BuildRecommendations(string? dataChoice, string deskRoute, bool sample)
    {
        var openDesk = new RecommendedActionDto("Open your desk", deskRoute, "See the workspace configured for your goal.");
        var runReport = new RecommendedActionDto("Run a report", "/reporting/run", "Produce a useful result and keep the evidence.");

        return dataChoice?.Trim().ToLowerInvariant() switch
        {
            "broker" => new[]
            {
                new RecommendedActionDto("Connect a broker", "/settings/providers", "Choose Connect, then Broker. Reading accounts and permission to trade are set separately."),
                openDesk,
                runReport
            },
            "market-data" => new[]
            {
                new RecommendedActionDto("Connect market data", "/settings/providers/data/setup", "Add a price source and check that it answers. Some sources need no key."),
                openDesk,
                runReport
            },
            // Saved by a version that did not ask which kind of connection was wanted.
            "provider" => new[]
            {
                new RecommendedActionDto("Connect a data provider", "/settings/providers", "Add provider credentials so your desk shows your own data. Paper and read-only options come first."),
                openDesk,
                runReport
            },
            "upload" => new[]
            {
                new RecommendedActionDto("Import your statement or holdings file", "/accounting/statement-import", "Upload the file you chose during setup and validate it before anything posts."),
                openDesk,
                runReport
            },
            "skip" => new[]
            {
                openDesk,
                new RecommendedActionDto("Add starting data when you are ready", "/accounting/statement-import", "Import a statement or holdings file, or connect a provider from Settings."),
                runReport
            },
            _ => new[]
            {
                openDesk,
                new RecommendedActionDto(sample ? "Review the sample statement" : "Add starting data", "/accounting/statement-import", "Import and validate a statement or holdings file."),
                runReport
            }
        };
    }

    private async Task<FirstRunState> ReadAsync(string username, CancellationToken ct)
    {
        var path = StatePath(username);
        if (!File.Exists(path))
            return FirstRunState.Empty;
        try
        {
            await using var stream = File.OpenRead(path);
            var state = await JsonSerializer.DeserializeAsync<FirstRunState>(stream, _json, ct).ConfigureAwait(false);
            if (state?.CompletedOutcomes is null)
                throw new JsonException();
            return state;
        }
        catch (JsonException)
        {
            throw new FirstRunProgressUnavailableException();
        }
    }

    private Task WriteAsync(string username, FirstRunState state, CancellationToken ct) =>
        AtomicFileWriter.WriteAsync(StatePath(username), JsonSerializer.Serialize(state, _json), ct);

    private Task ProvisionSamplePackAsync(string username, DemoTenantProvisioningReport? provisioning, CancellationToken ct)
    {
        // The manifest now records the exact populated snapshot loaded into the workspace plus what
        // the provisioner wrote into the real desk stores, so the pack reflects live workspace state
        // instead of a disconnected, unread blob.
        var pack = new
        {
            version = SamplePackVersion,
            label = "Sample · Paper",
            generatedAtUtc = DateTimeOffset.UtcNow,
            workspace = DemoTenantBlueprint.BuildSampleWorkspace(
                provisioning?.ReconciliationLoaded == true,
                provisioning?.StrategyRunLoaded == true,
                sampleHoldingsLoaded?.Invoke() == true),
            provisioning
        };
        return AtomicFileWriter.WriteAsync(SamplePath(username), JsonSerializer.Serialize(pack, _json), ct);
    }

    private string StatePath(string username) => Path.Combine(Root(username), "first-run.json");
    private string SamplePath(string username) => Path.Combine(Root(username), "sample-pack.json");
    private string Root(string username) => Path.Combine(DataRoot(), "workspaces", SafeSegment(username));

    private string DataRoot()
    {
        var effective = effectiveDataRoot?.Invoke();
        return string.IsNullOrWhiteSpace(effective) ? configStore.GetDataRoot() : effective;
    }
    private static string SafeSegment(string value) => string.Concat(value.Trim().ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '-'));
    private static string NormalizeDataChoice(string value) => value?.Trim().ToLowerInvariant() switch
    {
        "upload" => "upload",
        "broker" => "broker",
        "market-data" => "market-data",
        "provider" => "provider",
        "sample" => "sample",
        "skip" => "skip",
        _ => throw new ArgumentException("Choose upload, broker, market-data, provider, sample, or skip.", nameof(value))
    };

    private sealed record FirstRunState(
        bool IsComplete,
        string? Goal,
        string? StarterKitId,
        string? DataChoice,
        bool IsSample,
        string WorkspaceId,
        IReadOnlyDictionary<string, DateTimeOffset> CompletedOutcomes,
        DateTimeOffset? CompletedAtUtc,
        bool? ReconciliationLoaded = null,
        bool? StrategyLoaded = null,
        // Older writers asserted success even when no provisioner was registered.
        bool HasProvisioningEvidence = false,
        // Absent on files written before the first-sync step existed.
        bool TracksFirstSync = false)
    {
        public static FirstRunState Empty { get; } = new(false, null, null, null, false, "primary", new Dictionary<string, DateTimeOffset>(), null);
    }
}

internal sealed class FirstRunProgressUnavailableException() : Exception(
    "Saved setup progress could not be read. Ask the host administrator to recover the operator’s first-run.json file before retrying.")
{
}
