using Meridian.Contracts.Workstation;

namespace Meridian.Risk.Scenarios;

public sealed partial class MarginStressScenarioService
{
    /// <summary>
    /// Compares selected retained scenarios only on identical evidence and supported methodology.
    /// Reads no current financial sources and writes neither a run nor an authoritative record.
    /// </summary>
    public async Task<MarginStressRunComparisonDto> CompareAsync(
        MarginStressRunComparisonRequestDto request,
        Func<MarginStressRunOwner, bool>? isAccountVisible = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!MarginStressRunStore.IsValidRunId(request.ReferenceRunId) || !MarginStressRunStore.IsValidRunId(request.CandidateRunId)
            || string.IsNullOrWhiteSpace(request.ReferenceScenarioName) || string.IsNullOrWhiteSpace(request.CandidateScenarioName))
            throw new InvalidDataException("Select two retained runs and one explicit scenario from each run.");

        var reference = await ReadVisibleRecordAsync(request.ReferenceRunId, isAccountVisible, ct).ConfigureAwait(false);
        var candidate = request.ReferenceRunId == request.CandidateRunId
            ? reference
            : await ReadVisibleRecordAsync(request.CandidateRunId, isAccountVisible, ct).ConfigureAwait(false);
        var referenceScenario = FindScenario(reference.Run, request.ReferenceScenarioName);
        var candidateScenario = FindScenario(candidate.Run, request.CandidateScenarioName);

        var reasons = ComparisonIncompatibilities(reference, candidate);
        if (reasons.Count > 0)
        {
            return new MarginStressRunComparisonDto(reference.Run.RunId, candidate.Run.RunId, "NotComparable", reasons,
                referenceScenario.Scenario, candidateScenario.Scenario, [], [], AuthorityNote);
        }

        ValidateRetainedResults(reference.Run, ct);
        if (!ReferenceEquals(reference, candidate))
            ValidateRetainedResults(candidate.Run, ct);
        ct.ThrowIfCancellationRequested();

        // Validation above proves both results contain the complete, identical baseline population.
        var candidates = candidateScenario.Accounts.ToDictionary(
            static account => Key(account.ProviderId, account.AccountId), StringComparer.OrdinalIgnoreCase);
        var accounts = referenceScenario.Accounts.Select(account =>
        {
            ct.ThrowIfCancellationRequested();
            var other = candidates[Key(account.ProviderId, account.AccountId)];
            return new MarginStressAccountComparisonDto(account, other,
                StressedEquityChange: other.StressedEquity - account.StressedEquity,
                StressedHeadroomChange: other.StressedModeledHeadroom - account.StressedModeledHeadroom,
                HeadroomAfterFinancingChange: other.StressedHeadroomAfterFinancing - account.StressedHeadroomAfterFinancing,
                StressedFinancingCostChange: other.HorizonFinancingCostAtStressedRate - account.HorizonFinancingCostAtStressedRate);
        }).ToArray();
        var candidateCurrencies = candidateScenario.CurrencyTotals.ToDictionary(static total => total.Currency, StringComparer.OrdinalIgnoreCase);
        var currencies = referenceScenario.CurrencyTotals.Select(total =>
        {
            var other = candidateCurrencies[total.Currency];
            return new MarginStressCurrencyComparisonDto(total, other, other.StressedEquity - total.StressedEquity);
        }).ToArray();

        return new MarginStressRunComparisonDto(reference.Run.RunId, candidate.Run.RunId, "Comparable", [],
            referenceScenario.Scenario, candidateScenario.Scenario, accounts, currencies, AuthorityNote);
    }

    private static MarginStressScenarioResultDto FindScenario(MarginStressRunDto run, string name)
    {
        var matches = run.Scenarios?.Where(scenario => scenario?.Scenario is not null
            && string.Equals(scenario.Scenario.Name, name.Trim(), StringComparison.Ordinal)).ToArray();
        return matches is { Length: 1 }
            ? matches[0]
            : throw new InvalidDataException("The selected scenario is missing or ambiguous in its retained run.");
    }

    private static IReadOnlyList<string> ComparisonIncompatibilities(MarginStressRunRecord reference, MarginStressRunRecord candidate)
    {
        var reasons = new List<string>();
        if (!string.Equals(reference.Run.ModelId, candidate.Run.ModelId, StringComparison.Ordinal)
            || !string.Equals(reference.Run.ModelVersion, candidate.Run.ModelVersion, StringComparison.Ordinal))
            reasons.Add("The retained runs use different model identities or versions.");
        if (!UsesCurrentModel(reference.Run) || !UsesCurrentModel(candidate.Run))
            reasons.Add("Only runs from the current supported model can be compared. Older results remain available for inspection.");

        var referenceOwners = reference.Owners.Select(OwnerKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!referenceOwners.SetEquals(candidate.Owners.Select(OwnerKey)))
            reasons.Add("The retained runs have different financial owner scopes.");

        var referenceBaselines = reference.Run.Baselines.ToDictionary(
            static baseline => Key(baseline.ProviderId, baseline.AccountId), StringComparer.OrdinalIgnoreCase);
        var candidateBaselines = candidate.Run.Baselines.ToDictionary(
            static baseline => Key(baseline.ProviderId, baseline.AccountId), StringComparer.OrdinalIgnoreCase);
        if (!referenceBaselines.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(candidateBaselines.Keys))
            reasons.Add("The retained runs contain different account populations; partial intersections are not compared.");

        foreach (var (key, baseline) in referenceBaselines)
        {
            if (!candidateBaselines.TryGetValue(key, out var other))
                continue;
            if (string.IsNullOrWhiteSpace(baseline.Currency) || string.Equals(baseline.Currency, "MIXED", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(other.Currency) || string.Equals(other.Currency, "MIXED", StringComparison.OrdinalIgnoreCase))
                reasons.Add($"Account {baseline.ProviderId}/{baseline.AccountId} has no single reported currency for a financial comparison.");
            if (!string.Equals(baseline.Fingerprint, other.Fingerprint, StringComparison.Ordinal)
                || !string.Equals(baseline.EvidencePath, other.EvidencePath, StringComparison.Ordinal)
                || !string.Equals(baseline.Currency, other.Currency, StringComparison.Ordinal)
                || baseline.AsOf != other.AsOf)
            {
                reasons.Add($"Account {baseline.ProviderId}/{baseline.AccountId} has different baseline inputs or source evidence. Reuse a retained baseline to isolate assumption changes.");
            }
        }

        return reasons;
    }

    private static string OwnerKey(MarginStressRunOwner owner)
        => $"{owner.FundAccountId}\u001f{Key(owner.ProviderId, owner.AccountId)}";
}
