using Meridian.Contracts.Workstation;

namespace Meridian.Risk.Scenarios;

public sealed partial class MarginStressScenarioService
{
    private async Task<(IReadOnlyList<MarginStressBaselineDto> Baselines, IReadOnlyList<MarginStressRunOwner> Owners, string? SourceRunId)>
        ResolveRunBaselinesAsync(MarginStressRunRequestDto request, Func<MarginStressRunOwner, bool>? isAccountVisible, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (request.SourceRunId is not null)
        {
            if (!MarginStressRunStore.IsValidRunId(request.SourceRunId))
                throw new InvalidDataException("Select a valid retained source run; the baseline is never supplied by the caller.");
            if (request.Accounts is { Count: > 0 })
                throw new InvalidDataException("A retained source run uses its complete baseline set; account selectors cannot be combined with SourceRunId.");

            var source = await ReadVisibleRecordAsync(request.SourceRunId, isAccountVisible, ct).ConfigureAwait(false);
            RequireCurrentModel(source.Run);
            ValidateRetainedResults(source.Run, ct);
            return (source.Run.Baselines, source.Owners, source.Run.RunId);
        }

        var (accounts, owners) = await ReadAccountsAsync(isAccountVisible, ct).ConfigureAwait(false);
        var selected = SelectAccounts(accounts, request.Accounts);
        if (selected.Count == 0)
            throw new InvalidDataException("No retained brokerage account snapshots are visible to stress. Import a statement with account and position sections first.");

        var baselines = selected.Select(BuildBaseline).ToArray();
        var runOwners = baselines
            .SelectMany(baseline => owners.TryGetValue(Key(baseline.ProviderId, baseline.AccountId), out var found)
                ? found
                : [new MarginStressRunOwner(null, baseline.ProviderId, baseline.AccountId)])
            .Distinct()
            .ToArray();
        return (baselines, runOwners, null);
    }

    private async Task<MarginStressRunRecord> ReadVisibleRecordAsync(
        string runId, Func<MarginStressRunOwner, bool>? isAccountVisible, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var record = await store.GetAsync(runId, ct).ConfigureAwait(false);
        if (record is null || !IsRunVisible(record, isAccountVisible))
            throw new KeyNotFoundException("The stress run is not retained or not visible.");

        var run = record.Run;
        if (run is null || run.RunId != runId || !run.Retained || run.Baselines is not { Count: > 0 }
            || record.Owners is not { Count: > 0 })
            throw new InvalidDataException("The retained stress run has incomplete identity, baselines or ownership.");
        if (run.SourceRunId is not null && (!MarginStressRunStore.IsValidRunId(run.SourceRunId) || run.SourceRunId == run.RunId))
            throw new InvalidDataException("The retained stress run has invalid source-run lineage.");

        var baselineKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var baseline in run.Baselines)
        {
            ct.ThrowIfCancellationRequested();
            if (baseline is null || string.IsNullOrWhiteSpace(baseline.ProviderId) || string.IsNullOrWhiteSpace(baseline.AccountId)
                || baseline.Positions is null || baseline.Positions.Any(static position => position is null || string.IsNullOrWhiteSpace(position.Symbol))
                || !baselineKeys.Add(Key(baseline.ProviderId, baseline.AccountId)))
                throw new InvalidDataException("The retained stress run contains incomplete or duplicate account baselines.");
            if (!string.Equals(LinearAccountStressModel.ComputeFingerprint(baseline), baseline.Fingerprint, StringComparison.Ordinal))
                throw new InvalidDataException("A retained baseline no longer matches its fingerprint; it cannot be reused or compared.");
        }

        var ownerKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var owner in record.Owners)
        {
            if (owner is null || string.IsNullOrWhiteSpace(owner.ProviderId) || string.IsNullOrWhiteSpace(owner.AccountId))
                throw new InvalidDataException("The retained stress run has incomplete ownership.");
            ownerKeys.Add(Key(owner.ProviderId, owner.AccountId));
        }
        if (!baselineKeys.SetEquals(ownerKeys))
            throw new InvalidDataException("The retained stress run's owners do not match its baseline accounts.");

        return record;
    }

    private static bool UsesCurrentModel(MarginStressRunDto run)
        => string.Equals(run.ModelId, LinearAccountStressModel.ModelId, StringComparison.Ordinal)
           && string.Equals(run.ModelVersion, LinearAccountStressModel.ModelVersion, StringComparison.Ordinal);

    private static void RequireCurrentModel(MarginStressRunDto run)
    {
        if (!UsesCurrentModel(run))
            throw new InvalidDataException("The retained run uses an unsupported model identity or version. It remains readable, but cannot supply a revised run's baseline.");
    }

    /// <summary>Checks internal consistency without reading current account evidence or rewriting history.</summary>
    private static void ValidateRetainedResults(MarginStressRunDto run, CancellationToken ct)
    {
        if (run.Scenarios is not { Count: > 0 } || run.Scenarios.Any(static scenario => scenario is null || scenario.Scenario is null))
            throw new InvalidDataException("The retained stress run has no complete scenario definitions.");
        try
        {
            var scenarios = NormalizeScenarios(run.Scenarios.Select(static scenario => scenario.Scenario).ToArray());
            var recomputed = EvaluateScenarios(run.Baselines, scenarios, ct);
            if (!SameJson(recomputed, run.Scenarios))
                throw new InvalidDataException("The retained scenario results do not reproduce from their frozen baselines and assumptions.");

            if (run.Proposals is { Count: > 0 })
            {
                if (run.Proposals.Any(static proposal => proposal is null || proposal.Proposal is null))
                    throw new InvalidDataException("The retained stress run has incomplete proposal definitions.");
                var proposals = NormalizeProposals(run.Proposals.Select(static proposal => proposal.Proposal).ToArray());
                if (!SameJson(EvaluateProposals(run.Baselines, proposals, recomputed, ct), run.Proposals))
                    throw new InvalidDataException("The retained proposal results do not reproduce from their frozen inputs.");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or OverflowException)
        {
            throw new InvalidDataException("The retained stress inputs cannot be evaluated by the supported model.", ex);
        }
    }
}
