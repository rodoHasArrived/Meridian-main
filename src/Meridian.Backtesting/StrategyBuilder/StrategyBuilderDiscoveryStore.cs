using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Archival;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Keeps discovery screens a user wants to rerun, with what each shortlisted the last time it ran,
/// and research populations: frozen shortlists that never change once written. One JSON file each,
/// partitioned by tenant and company.
/// </summary>
public sealed class StrategyBuilderDiscoveryStore
{
    /// <summary>Most saved screens one tenant and company may keep.</summary>
    public const int MaxScreens = 100;

    /// <summary>Most research populations one tenant and company may keep.</summary>
    public const int MaxPopulations = 500;

    /// <summary>Most runs a saved screen's history keeps; older ones drop off.</summary>
    public const int MaxHistory = 30;

    private readonly string _screens;
    private readonly string _populations;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeProvider _clock;

    /// <summary>Creates a store under <paramref name="dataRoot"/>.</summary>
    public StrategyBuilderDiscoveryStore(string dataRoot, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        var root = Path.Combine(Path.GetFullPath(dataRoot), "strategies", "builder", "discovery");
        _screens = Path.Combine(root, "screens");
        _populations = Path.Combine(root, "populations");
        _clock = clock ?? TimeProvider.System;
    }

    // ------------------------------------------------------------------ //
    //  Saved screens                                                       //
    // ------------------------------------------------------------------ //

    /// <summary>Saves a screen without its date. Null when the scope already keeps <see cref="MaxScreens"/>.</summary>
    public async Task<StrategyBuilderDiscoverySavedScreen?> SaveScreenAsync(
        string tenantId, string companyId, string actor, string? name, StrategyBuilderDiscoveryRequest screen, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(screen);
        var directory = Scope(_screens, tenantId, companyId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Count(directory) >= MaxScreens)
                return null;
            var saved = new StrategyBuilderDiscoverySavedScreen(
                NewId(), Name(name, "Discovery screen"), _clock.GetUtcNow(), Actor(actor), screen with { AsOf = null });
            await WriteAsync(directory, saved.ScreenId, saved, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoverySavedScreen, ct).ConfigureAwait(false);
            return saved;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Saved screens of the scope, by name.</summary>
    public async Task<IReadOnlyList<StrategyBuilderDiscoverySavedScreen>> ListScreensAsync(string tenantId, string companyId, CancellationToken ct = default)
    {
        var screens = await ReadAllAsync(Scope(_screens, tenantId, companyId), StrategyBuilderJsonContext.Default.StrategyBuilderDiscoverySavedScreen, ct).ConfigureAwait(false);
        return [.. screens.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.ScreenId, StringComparer.Ordinal)];
    }

    /// <summary>One saved screen, or null.</summary>
    public Task<StrategyBuilderDiscoverySavedScreen?> GetScreenAsync(string tenantId, string companyId, string screenId, CancellationToken ct = default) =>
        IsValidId(screenId)
            ? ReadAsync(Path.Combine(Scope(_screens, tenantId, companyId), $"{screenId}.json"), StrategyBuilderJsonContext.Default.StrategyBuilderDiscoverySavedScreen, ct)
            : Task.FromResult<StrategyBuilderDiscoverySavedScreen?>(null);

    /// <summary>Deletes a saved screen. False when there was none.</summary>
    public async Task<bool> DeleteScreenAsync(string tenantId, string companyId, string screenId, CancellationToken ct = default)
    {
        if (!IsValidId(screenId))
            return false;
        var path = Path.Combine(Scope(_screens, tenantId, companyId), $"{screenId}.json");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path))
                return false;
            File.Delete(path);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Records what a saved screen just found and explains how the shortlist changed since its
    /// previous run. Null when the screen no longer exists. A result that is not complete is not
    /// recorded as complete: candidates it could not read keep their previous state.
    /// </summary>
    public async Task<StrategyBuilderDiscoverySavedRun?> RecordRunAsync(
        string tenantId, string companyId, string screenId, StrategyBuilderDiscoveryResponse result, CancellationToken ct = default) =>
        await RecordRunAsync(tenantId, companyId, screenId, result, StrategyBuilderDiscoveryRunTrigger.Manual, ct).ConfigureAwait(false);

    /// <inheritdoc cref="RecordRunAsync(string, string, string, StrategyBuilderDiscoveryResponse, CancellationToken)"/>
    /// <param name="trigger">Who started the run; kept in the screen's history.</param>
    public async Task<StrategyBuilderDiscoverySavedRun?> RecordRunAsync(
        string tenantId, string companyId, string screenId, StrategyBuilderDiscoveryResponse result,
        StrategyBuilderDiscoveryRunTrigger trigger, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!IsValidId(screenId) || result.Rows is null)
            return null;

        var directory = Scope(_screens, tenantId, companyId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = Path.Combine(directory, $"{screenId}.json");
            if (await ReadAsync(path, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoverySavedScreen, ct).ConfigureAwait(false) is not { } saved)
                return null;

            var previous = saved.LastRun?.Members ?? [];
            var before = previous.ToDictionary(m => (m.IdentityKey, m.Symbol));
            var now = result.Rows.ToDictionary(row => (row.IdentityKey, row.Symbol));
            var entered = new List<StrategyBuilderDiscoveryMembershipChange>();
            var left = new List<StrategyBuilderDiscoveryMembershipChange>();
            var unresolved = new List<StrategyBuilderDiscoveryMembershipChange>();
            var members = new List<StrategyBuilderDiscoveryMemberState>();
            var changes = new List<StrategyBuilderDiscoveryInputChange>();

            foreach (var row in result.Rows)
            {
                var state = new StrategyBuilderDiscoveryMemberState(row.IdentityKey, row.Symbol, row.Status, row.Shortlisted, row.Criteria, row.Restrictions)
                {
                    ReportedInputs = row.Metrics.Where(m => m.Fact is not null).ToArray()
                };
                before.TryGetValue((row.IdentityKey, row.Symbol), out var prior);
                if (row.Status == StrategyBuilderDiscoveryStatus.NoData && prior is { Shortlisted: true })
                {
                    unresolved.Add(new(row.IdentityKey, row.Symbol, [$"Could not be evaluated this time ({row.Quality.Findings.FirstOrDefault() ?? "no data"}); its previous standing is kept."]));
                    members.Add(prior);
                    continue;
                }

                // A new filing or backdated link can leave membership and even the value unchanged.
                if (prior?.ReportedInputs is { } old && (old.Count != state.ReportedInputs.Count
                    || old.Zip(state.ReportedInputs).Any(pair =>
                        pair.First with { Inputs = null } != pair.Second with { Inputs = null }
                        || !(pair.First.Inputs ?? []).SequenceEqual(pair.Second.Inputs ?? []))))
                    changes.Add(new(row.IdentityKey, row.Symbol, old, state.ReportedInputs));
                members.Add(state);
                if (row.Shortlisted && prior is not { Shortlisted: true } && saved.LastRun is not null)
                    entered.Add(new(row.IdentityKey, row.Symbol, Explain(prior, state, previous)));
                else if (!row.Shortlisted && prior is { Shortlisted: true })
                    left.Add(new(row.IdentityKey, row.Symbol, Explain(prior, state, previous)));
            }

            foreach (var prior in previous.Where(m => m.Shortlisted && !now.ContainsKey((m.IdentityKey, m.Symbol))))
            {
                var successor = result.Rows.FirstOrDefault(row => row.Symbol.Equals(prior.Symbol, StringComparison.Ordinal));
                left.Add(new(prior.IdentityKey, prior.Symbol,
                [
                    successor is null
                        ? $"{prior.Symbol} was not in this run's universe."
                        : $"{prior.Symbol} now names a different security ({successor.IdentityKey}); the security that carried it before is no longer screened under it."
                ]));
            }

            var ranAt = _clock.GetUtcNow();
            var record = new StrategyBuilderDiscoveryRunRecord(ranAt, result.AsOf, result.CriteriaHash, members);
            var firstRun = saved.LastRun is null;
            var reportedEntered = firstRun
                ? [.. result.Rows.Where(r => r.Shortlisted).Select(r => new StrategyBuilderDiscoveryMembershipChange(r.IdentityKey, r.Symbol, ["First run."]))]
                : entered;
            var entry = new StrategyBuilderDiscoveryRunHistoryEntry(
                ranAt, result.AsOf, trigger, result.CriteriaHash, result.Shortlist?.Count ?? result.Rows.Count(r => r.Shortlisted),
                result.Complete, firstRun, reportedEntered, left, unresolved);
            var updated = saved with { LastRun = record, History = Append(saved.History, entry) };
            await WriteAsync(directory, screenId, updated, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoverySavedScreen, ct).ConfigureAwait(false);
            return new StrategyBuilderDiscoverySavedRun(updated, result, reportedEntered, left, unresolved, !firstRun, saved.LastRun?.AsOf)
            { ChangedInputs = changes };
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Records a run that produced no result, so a monitored screen that cannot run is seen rather
    /// than silently skipped. The shortlist it last recorded is unchanged. Null when the screen no
    /// longer exists.
    /// </summary>
    public async Task<StrategyBuilderDiscoverySavedScreen?> RecordFailedRunAsync(
        string tenantId, string companyId, string screenId, DateOnly asOf, StrategyBuilderDiscoveryRunTrigger trigger, string error,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        return await UpdateScreenAsync(tenantId, companyId, screenId, saved => saved with
        {
            History = Append(saved.History, new StrategyBuilderDiscoveryRunHistoryEntry(
                _clock.GetUtcNow(), asOf, trigger, null, 0, Complete: false, FirstRun: false, [], [], [], error))
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Turns daily monitoring of a saved screen on for the caller's tenant and company, or off.
    /// Null when the screen does not exist in that scope.
    /// </summary>
    public Task<StrategyBuilderDiscoverySavedScreen?> SetMonitorAsync(
        string tenantId, string companyId, string screenId, bool enabled, string actor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(companyId);
        return UpdateScreenAsync(tenantId, companyId, screenId, saved => saved with
        {
            Monitor = !enabled ? null : saved.Monitor ?? new StrategyBuilderDiscoveryMonitor(tenantId, companyId, Actor(actor), _clock.GetUtcNow())
        }, ct);
    }

    /// <summary>
    /// Marks a saved screen's runs as reviewed up to <paramref name="through"/> (the newest run when
    /// null). A run recorded after the one the reviewer saw stays unreviewed. Null when the screen
    /// does not exist.
    /// </summary>
    public Task<StrategyBuilderDiscoverySavedScreen?> MarkReviewedAsync(
        string tenantId, string companyId, string screenId, string actor, DateTimeOffset? through, CancellationToken ct = default) =>
        UpdateScreenAsync(tenantId, companyId, screenId, saved =>
        {
            var newest = saved.History?.FirstOrDefault()?.RanAt;
            if (newest is null)
                return saved;
            var mark = through is { } seen && seen < newest.Value ? seen : newest.Value;
            return saved.ReviewedThrough >= mark ? saved : saved with { ReviewedThrough = mark, ReviewedBy = Actor(actor) };
        }, ct);

    /// <summary>
    /// Runs recorded since the last review that need a person's attention: a candidate joined or
    /// left the shortlist, a previously shortlisted candidate could not be read, or the run failed
    /// or was incomplete. Newest first. A first run, which has nothing to compare with, needs none.
    /// </summary>
    public static IReadOnlyList<StrategyBuilderDiscoveryRunHistoryEntry> AwaitingReview(StrategyBuilderDiscoverySavedScreen saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        return [.. (saved.History ?? []).Where(entry =>
            (saved.ReviewedThrough is null || entry.RanAt > saved.ReviewedThrough.Value)
            && (entry.Error is not null || !entry.Complete || entry.Unresolved.Count > 0
                || (!entry.FirstRun && entry.Entered.Count + entry.Left.Count > 0)))];
    }

    /// <summary>
    /// Every saved screen with daily monitoring turned on, across all scopes, for the monitor to
    /// rerun. A screen whose recorded scope does not match the folder it is stored in is skipped,
    /// so a run can only ever be recorded where the screen was saved.
    /// </summary>
    public async Task<IReadOnlyList<StrategyBuilderDiscoverySavedScreen>> ListMonitoredScreensAsync(CancellationToken ct = default)
    {
        if (!Directory.Exists(_screens))
            return [];
        var monitored = new List<StrategyBuilderDiscoverySavedScreen>();
        foreach (var directory in Directory.EnumerateDirectories(_screens).Order(StringComparer.Ordinal))
        {
            var folder = Path.GetFileName(directory);
            foreach (var saved in await ReadAllAsync(directory, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoverySavedScreen, ct).ConfigureAwait(false))
            {
                if (saved.Monitor is { } monitor
                    && !string.IsNullOrWhiteSpace(monitor.TenantId) && !string.IsNullOrWhiteSpace(monitor.CompanyId)
                    && string.Equals(StrategyDefinitionStore.ScopeKey(monitor.TenantId, monitor.CompanyId), folder, StringComparison.Ordinal))
                {
                    monitored.Add(saved);
                }
            }
        }

        return [.. monitored.OrderBy(s => s.ScreenId, StringComparer.Ordinal)];
    }

    private async Task<StrategyBuilderDiscoverySavedScreen?> UpdateScreenAsync(
        string tenantId, string companyId, string screenId, Func<StrategyBuilderDiscoverySavedScreen, StrategyBuilderDiscoverySavedScreen> change,
        CancellationToken ct)
    {
        if (!IsValidId(screenId))
            return null;
        var directory = Scope(_screens, tenantId, companyId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await ReadAsync(Path.Combine(directory, $"{screenId}.json"), StrategyBuilderJsonContext.Default.StrategyBuilderDiscoverySavedScreen, ct).ConfigureAwait(false) is not { } saved)
                return null;
            var updated = change(saved);
            if (!ReferenceEquals(updated, saved))
                await WriteAsync(directory, screenId, updated, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoverySavedScreen, ct).ConfigureAwait(false);
            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static IReadOnlyList<StrategyBuilderDiscoveryRunHistoryEntry> Append(
        IReadOnlyList<StrategyBuilderDiscoveryRunHistoryEntry>? history, StrategyBuilderDiscoveryRunHistoryEntry entry) =>
        [entry, .. (history ?? []).Take(MaxHistory - 1)];

    private static IReadOnlyList<string> Explain(
        StrategyBuilderDiscoveryMemberState? prior, StrategyBuilderDiscoveryMemberState now, IReadOnlyList<StrategyBuilderDiscoveryMemberState> previous)
    {
        if (prior is null)
        {
            var namesake = previous.FirstOrDefault(m => m.Symbol.Equals(now.Symbol, StringComparison.Ordinal));
            return
            [
                namesake is null
                    ? $"{now.Symbol} was not screened in the previous run."
                    : $"{now.Symbol} now names a different security ({now.IdentityKey}); the previous run screened {namesake.IdentityKey} under it."
            ];
        }

        var reasons = new List<string>();
        foreach (var current in now.Criteria)
        {
            var before = prior.Criteria.FirstOrDefault(c => c.Criterion == current.Criterion);
            if (before is null || before.Outcome == current.Outcome)
                continue;
            reasons.Add(current.Evidence is { } evidence && evidence != before.Evidence
                ? $"{current.Description}: {Word(before)} → {Word(current)}. Now: {evidence}{(before.Evidence is { } was ? $"; before: {was}" : "")}."
                : $"{current.Description}: {Word(before)} → {Word(current)}.");
        }

        var added = (now.Restrictions ?? []).Except(prior.Restrictions ?? []).ToArray();
        var lifted = (prior.Restrictions ?? []).Except(now.Restrictions ?? []).ToArray();
        reasons.AddRange(added.Select(r => $"Now restricted: {r}"));
        reasons.AddRange(lifted.Select(r => $"No longer restricted: {r}"));
        if (reasons.Count == 0)
            reasons.Add($"Status {prior.Status} → {now.Status}.");
        return reasons;

        static string Word(StrategyBuilderDiscoveryCriterionResult result) => result.Outcome switch
        {
            StrategyBuilderDiscoveryOutcome.Met => $"met at {result.Value?.ToString("0.######", CultureInfo.InvariantCulture)}",
            StrategyBuilderDiscoveryOutcome.NotMet => $"not met at {result.Value?.ToString("0.######", CultureInfo.InvariantCulture)}",
            _ => $"unknown ({result.Reason})"
        };
    }

    // ------------------------------------------------------------------ //
    //  Research populations                                                //
    // ------------------------------------------------------------------ //

    /// <summary>
    /// Freezes a screen result's shortlist as a research population. Null when the scope already
    /// keeps <see cref="MaxPopulations"/>.
    /// </summary>
    public async Task<StrategyBuilderResearchPopulation?> CreatePopulationAsync(
        string tenantId, string companyId, string actor, string? name, StrategyBuilderDiscoveryRequest effectiveScreen,
        StrategyBuilderDiscoveryResponse result, CancellationToken ct = default) =>
        await CreatePopulationAsync(tenantId, companyId, actor, name, effectiveScreen, result, sourceCheck: null, ct).ConfigureAwait(false);

    /// <inheritdoc cref="CreatePopulationAsync(string, string, string, string?, StrategyBuilderDiscoveryRequest, StrategyBuilderDiscoveryResponse, CancellationToken)"/>
    /// <param name="sourceCheck">The source cross-check to keep with it; included in its content hash.</param>
    public async Task<StrategyBuilderResearchPopulation?> CreatePopulationAsync(
        string tenantId, string companyId, string actor, string? name, StrategyBuilderDiscoveryRequest effectiveScreen,
        StrategyBuilderDiscoveryResponse result, StrategyBuilderPopulationSourceCheck? sourceCheck, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(effectiveScreen);
        ArgumentNullException.ThrowIfNull(result);
        var members = (result.Rows ?? []).Where(row => row.Shortlisted)
            .Select(row => new StrategyBuilderPopulationMember(row.IdentityKey, row.Symbol, row.SecurityId, row.Status, row.Rank.Position, row.Metrics))
            .ToArray();
        var contentHash = PopulationContentHash(effectiveScreen, members, sourceCheck);
        var directory = Scope(_populations, tenantId, companyId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Count(directory) >= MaxPopulations)
                return null;
            var population = new StrategyBuilderResearchPopulation(
                NewId(), Name(name, $"Population as of {result.AsOf:yyyy-MM-dd}"), _clock.GetUtcNow(), Actor(actor),
                effectiveScreen, result.CriteriaHash, members,
                contentHash, result.Limitations ?? [], sourceCheck);
            await WriteAsync(directory, population.PopulationId, population, StrategyBuilderJsonContext.Default.StrategyBuilderResearchPopulation, ct).ConfigureAwait(false);
            return population;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Research populations of the scope, newest first.</summary>
    public async Task<IReadOnlyList<StrategyBuilderResearchPopulation>> ListPopulationsAsync(string tenantId, string companyId, CancellationToken ct = default)
    {
        var populations = await ReadAllAsync(Scope(_populations, tenantId, companyId), StrategyBuilderJsonContext.Default.StrategyBuilderResearchPopulation, ct).ConfigureAwait(false);
        return [.. populations.Where(IsIntactPopulation).OrderByDescending(p => p.CreatedAt).ThenBy(p => p.PopulationId, StringComparer.Ordinal)];
    }

    /// <summary>One research population, or null.</summary>
    public async Task<StrategyBuilderResearchPopulation?> GetPopulationAsync(string tenantId, string companyId, string populationId, CancellationToken ct = default)
    {
        if (!IsValidId(populationId))
            return null;
        var population = await ReadAsync(Path.Combine(Scope(_populations, tenantId, companyId), $"{populationId}.json"),
            StrategyBuilderJsonContext.Default.StrategyBuilderResearchPopulation, ct).ConfigureAwait(false);
        return population is not null && population.PopulationId == populationId && IsIntactPopulation(population)
            ? population : null;
    }

    private static bool IsIntactPopulation(StrategyBuilderResearchPopulation population) =>
        population.Screen is not null && population.Members is not null && population.Limitations is not null
        && Sha256Digest.FixedEquals(PopulationContentHash(population.Screen, population.Members, population.SourceCheck), population.ContentHash);

    private static string PopulationContentHash(StrategyBuilderDiscoveryRequest screen, IReadOnlyList<StrategyBuilderPopulationMember> members,
        StrategyBuilderPopulationSourceCheck? sourceCheck)
    {
        var screenJson = JsonSerializer.Serialize(screen, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoveryRequest);
        var membersJson = string.Join("\n", members.Select(member => JsonSerializer.Serialize(member, StrategyBuilderJsonContext.Default.StrategyBuilderPopulationMember)));
        // A population frozen without a cross-check hashes exactly as before; one with a check
        // binds it to the hash, so the recorded check cannot be swapped without changing it.
        if (sourceCheck is not null)
            membersJson += "\n" + JsonSerializer.Serialize(sourceCheck, StrategyBuilderJsonContext.Default.StrategyBuilderPopulationSourceCheck);
        return Sha256Digest.ComputeUtf8(screenJson + "\n" + membersJson);
    }

    // ------------------------------------------------------------------ //
    //  Files                                                               //
    // ------------------------------------------------------------------ //

    private static string NewId() => Guid.NewGuid().ToString("N")[..16];

    private static string Name(string? name, string fallback)
    {
        var trimmed = (name ?? "").Trim();
        return trimmed.Length == 0 ? fallback : trimmed[..Math.Min(trimmed.Length, 120)];
    }

    private static string Actor(string actor) => string.IsNullOrWhiteSpace(actor) ? "unknown" : actor;

    private static int Count(string directory) =>
        Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.json").Count() : 0;

    private static bool IsValidId(string? id) =>
        id is { Length: >= 1 and <= 32 } && id.All(c => c is (>= 'a' and <= 'f') or (>= '0' and <= '9'));

    private static string Scope(string root, string tenantId, string companyId) =>
        Path.Combine(root, StrategyDefinitionStore.ScopeKey(tenantId, companyId));

    private static async Task WriteAsync<T>(string directory, string id, T value, JsonTypeInfo<T> type, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        await AtomicFileWriter.WriteAsync(Path.Combine(directory, $"{id}.json"), JsonSerializer.Serialize(value, type), ct).ConfigureAwait(false);
    }

    private static async Task<T?> ReadAsync<T>(string path, JsonTypeInfo<T> type, CancellationToken ct)
        where T : class
    {
        if (!File.Exists(path))
            return null;
        try
        {
            return JsonSerializer.Deserialize(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), type);
        }
        catch (JsonException)
        {
            // A file this store cannot read is not one it can vouch for.
            return null;
        }
    }

    private static async Task<IReadOnlyList<T>> ReadAllAsync<T>(string directory, JsonTypeInfo<T> type, CancellationToken ct)
        where T : class
    {
        if (!Directory.Exists(directory))
            return [];
        var items = new List<T>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            if (await ReadAsync(file, type, ct).ConfigureAwait(false) is { } item)
                items.Add(item);
        }

        return items;
    }
}
