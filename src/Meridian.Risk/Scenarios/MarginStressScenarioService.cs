using System.Text.Json;
using Meridian.Contracts.Workstation;

namespace Meridian.Risk.Scenarios;

/// <summary>
/// Runs hypothetical stress scenarios against the same retained brokerage account baselines the
/// Margin Control Center shows (through <see cref="IMarginStressBaselineSource"/>), retains runs on
/// request, and re-verifies retained runs.
/// </summary>
/// <remarks>
/// Read-only with respect to financial state: it reads retained statement evidence through the
/// baseline source, evaluates <see cref="LinearAccountStressModel"/> (and hypothetical
/// <see cref="MarginStressProposalModel"/> proposals on copies of the baseline)
/// in memory and writes only its own run files. It never creates orders, transfers, borrowing,
/// journal entries or certifications, whatever a scenario shows.
/// </remarks>
public sealed class MarginStressScenarioService(
    IMarginStressBaselineSource baselines,
    MarginStressRunStore store)
{
    public const string AuthorityNote =
        "Hypothetical results from a simplified Meridian model. They are not balances, not broker margin requirements and not forecasts, and nothing here places orders, moves cash or collateral, or changes borrowing.";

    private const int MaxListedRuns = 500;

    private static readonly JsonSerializerOptions CompareOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Evaluates every requested scenario against one consistent set of baselines.</summary>
    /// <exception cref="InvalidDataException">The request or a scenario is invalid.</exception>
    /// <exception cref="KeyNotFoundException">A selected account is not visible or has no retained snapshot.</exception>
    public async Task<MarginStressRunDto> RunAsync(
        MarginStressRunRequestDto request,
        string? actor,
        Func<MarginStressRunOwner, bool>? isAccountVisible = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var scenarios = NormalizeScenarios(request.Scenarios);
        var proposals = NormalizeProposals(request.Proposals);
        if (request.Note is { Length: > 500 })
            throw new InvalidDataException("The run note must be 500 characters or fewer.");

        var (accounts, owners) = await ReadAccountsAsync(isAccountVisible, ct).ConfigureAwait(false);
        var selected = SelectAccounts(accounts, request.Accounts);
        if (selected.Count == 0)
            throw new InvalidDataException("No retained brokerage account snapshots are visible to stress. Import a statement with account and position sections first.");

        var baselines = selected.Select(BuildBaseline).ToArray();
        ct.ThrowIfCancellationRequested();
        var scenarioResults = EvaluateScenarios(baselines, scenarios, ct);
        IReadOnlyList<MarginStressProposalResultDto>? proposalResults = null;
        if (proposals.Count > 0)
        {
            try
            {
                proposalResults = EvaluateProposals(baselines, proposals, scenarioResults, ct);
            }
            catch (ArgumentException ex)
            {
                throw new InvalidDataException(ex.Message, ex);
            }
        }

        var run = new MarginStressRunDto(
            RunId: Guid.NewGuid().ToString("N"),
            ExecutedAtUtc: DateTimeOffset.UtcNow,
            ExecutedBy: string.IsNullOrWhiteSpace(actor) ? null : actor.Trim(),
            ModelId: LinearAccountStressModel.ModelId,
            ModelVersion: LinearAccountStressModel.ModelVersion,
            Retained: request.Retain,
            Note: string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
            Baselines: baselines,
            Scenarios: scenarioResults,
            Methodology: LinearAccountStressModel.Methodology,
            Limitations: LinearAccountStressModel.Limitations,
            AuthorityNote: AuthorityNote,
            Proposals: proposalResults);

        if (request.Retain)
        {
            var runOwners = baselines
                .SelectMany(baseline => owners.TryGetValue(Key(baseline.ProviderId, baseline.AccountId), out var found)
                    ? found
                    : [new MarginStressRunOwner(null, baseline.ProviderId, baseline.AccountId)])
                .Distinct()
                .ToArray();
            await store.SaveAsync(new MarginStressRunRecord(run, runOwners), ct).ConfigureAwait(false);
        }

        return run;
    }

    public async Task<IReadOnlyList<MarginStressRunSummaryDto>> ListAsync(
        Func<MarginStressRunOwner, bool>? isAccountVisible = null,
        CancellationToken ct = default)
    {
        var (runs, _) = await store.ListAsync(ct).ConfigureAwait(false);
        return runs
            .Where(record => IsRunVisible(record, isAccountVisible))
            .Take(MaxListedRuns)
            .Select(static record => new MarginStressRunSummaryDto(
                RunId: record.Run.RunId,
                ExecutedAtUtc: record.Run.ExecutedAtUtc,
                ExecutedBy: record.Run.ExecutedBy,
                ModelVersion: record.Run.ModelVersion,
                Note: record.Run.Note,
                ScenarioNames: record.Run.Scenarios.Select(static s => s.Scenario.Name).ToArray(),
                AccountCount: record.Run.Baselines.Count,
                ModeledBreachCount: record.Run.Scenarios.Sum(static s => s.Accounts.Count(static a => a.ModeledBreach == true)),
                ProposalCount: record.Run.Proposals?.Count ?? 0))
            .ToArray();
    }

    /// <summary>The retained run exactly as produced, or null when absent or not visible.</summary>
    public async Task<MarginStressRunDto?> GetAsync(
        string runId,
        Func<MarginStressRunOwner, bool>? isAccountVisible = null,
        CancellationToken ct = default)
    {
        var record = await store.GetAsync(runId, ct).ConfigureAwait(false);
        return record is not null && IsRunVisible(record, isAccountVisible) ? record.Run : null;
    }

    /// <summary>
    /// Re-evaluates a retained run from its own retained baselines with the current model, and
    /// compares each baseline with the evidence retained now. The retained run is not changed.
    /// </summary>
    public async Task<MarginStressRunVerificationDto?> VerifyAsync(
        string runId,
        Func<MarginStressRunOwner, bool>? isAccountVisible = null,
        CancellationToken ct = default)
    {
        var record = await store.GetAsync(runId, ct).ConfigureAwait(false);
        if (record is null || !IsRunVisible(record, isAccountVisible))
            return null;

        var run = record.Run;
        var differences = new List<string>();
        foreach (var baseline in run.Baselines)
        {
            if (!string.Equals(LinearAccountStressModel.ComputeFingerprint(baseline), baseline.Fingerprint, StringComparison.Ordinal))
                differences.Add($"Retained baseline {baseline.ProviderId}/{baseline.AccountId} no longer matches its fingerprint.");
        }

        var baselineAltered = differences.Count > 0;
        IReadOnlyList<MarginStressScenarioResultDto> recomputed;
        try
        {
            recomputed = EvaluateScenarios(run.Baselines, run.Scenarios.Select(static s => s.Scenario).ToArray(), ct);
        }
        catch (ArgumentException ex)
        {
            // The retained assumptions no longer pass the current model's validation.
            differences.Add($"The current model cannot evaluate the retained scenarios: {ex.Message}");
            recomputed = [];
        }

        // Runs retained before model v3 have no cure figures; compare only what they produced.
        var comparable = HasCure(run.ModelVersion)
            ? recomputed
            : recomputed.Select(static result => result with
            {
                Accounts = result.Accounts.Select(static account => account with { Cure = null }).ToArray()
            }).ToArray();
        for (var i = 0; i < comparable.Count; i++)
        {
            var retained = run.Scenarios[i];
            var current = comparable[i];
            var unmatched = current.Accounts.ToDictionary(
                account => Key(account.ProviderId, account.AccountId), StringComparer.OrdinalIgnoreCase);
            foreach (var account in retained.Accounts ?? [])
            {
                if (!unmatched.Remove(Key(account.ProviderId, account.AccountId), out var match) || !SameJson(match, account))
                    differences.Add($"Scenario '{retained.Scenario.Name}', account {account.ProviderId}/{account.AccountId}: the current model gives a different result.");
            }
            foreach (var missing in unmatched.Values)
                differences.Add($"Scenario '{retained.Scenario.Name}': retained account result {missing.ProviderId}/{missing.AccountId} is missing.");

            if (!SameJson(current.CurrencyTotals, retained.CurrencyTotals))
                differences.Add($"Scenario '{retained.Scenario.Name}': retained currency totals differ from the recomputed totals.");
        }

        VerifyProposals(run, recomputed, differences, ct);

        var status = baselineAltered
            ? "RetainedBaselineAltered"
            : differences.Count == 0
                ? "Reproduced"
                : string.Equals(run.ModelVersion, LinearAccountStressModel.ModelVersion, StringComparison.Ordinal)
                    ? "NotReproduced"
                    : "ModelVersionChanged";

        var (accounts, _) = await ReadAccountsAsync(isAccountVisible, ct).ConfigureAwait(false);
        var drift = run.Baselines.Select(baseline =>
        {
            var current = accounts.FirstOrDefault(account =>
                string.Equals(account.ProviderId, baseline.ProviderId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(account.AccountId, baseline.AccountId, StringComparison.OrdinalIgnoreCase));
            if (current is null)
            {
                return new MarginStressBaselineDriftDto(
                    baseline.ProviderId, baseline.AccountId, "NotAvailable", baseline.Fingerprint, null, baseline.AsOf, null);
            }

            var currentBaseline = BuildBaseline(current);
            return new MarginStressBaselineDriftDto(
                baseline.ProviderId,
                baseline.AccountId,
                string.Equals(currentBaseline.Fingerprint, baseline.Fingerprint, StringComparison.Ordinal) ? "Unchanged" : "Changed",
                baseline.Fingerprint,
                currentBaseline.Fingerprint,
                baseline.AsOf,
                currentBaseline.AsOf);
        }).ToArray();

        return new MarginStressRunVerificationDto(
            RunId: run.RunId,
            RetainedModelVersion: run.ModelVersion,
            CurrentModelVersion: LinearAccountStressModel.ModelVersion,
            ReproductionStatus: status,
            Differences: differences,
            BaselineDrift: drift);
    }

    /// <summary>Builds the model's baseline from one Margin Control Center account.</summary>
    public static MarginStressBaselineDto BuildBaseline(MarginControlAccountDto account)
    {
        ArgumentNullException.ThrowIfNull(account);
        var currency = account.Currency?.Trim().ToUpperInvariant() ?? string.Empty;
        var positions = (account.PositionContributions ?? [])
            .Select(position =>
            {
                var treatment = LinearAccountStressModel.ClassifyPosition(
                    position.Symbol, position.Quantity, position.MarketValue, position.Currency, currency);
                return new MarginStressBaselinePositionDto(
                    Symbol: position.Symbol,
                    Quantity: position.Quantity,
                    MarketValue: treatment == MarginStressPositionTreatments.Unvalued ? null : position.MarketValue,
                    Currency: position.Currency,
                    Treatment: treatment);
            })
            .OrderBy(static position => position.Symbol, StringComparer.Ordinal)
            .ToArray();
        var baseline = new MarginStressBaselineDto(
            ProviderId: account.ProviderId,
            AccountId: account.AccountId,
            Currency: currency,
            AsOf: account.AsOf,
            EvidencePath: account.EvidencePath,
            MarginRegime: account.MarginRegime,
            ReportedEquity: account.Equity,
            ReportedCash: account.Cash,
            ProviderMarginLoan: account.ProviderMarginLoan,
            ProviderMaintenanceMargin: account.ProviderMaintenanceMargin,
            ProviderExcessLiquidity: account.ProviderExcessLiquidity,
            Positions: positions,
            Fingerprint: string.Empty);
        return baseline with { Fingerprint = LinearAccountStressModel.ComputeFingerprint(baseline) };
    }

    private static IReadOnlyList<MarginStressScenarioResultDto> EvaluateScenarios(
        IReadOnlyList<MarginStressBaselineDto> baselines,
        IReadOnlyList<MarginStressScenarioDto> scenarios,
        CancellationToken ct)
    {
        var results = new List<MarginStressScenarioResultDto>(scenarios.Count);
        foreach (var scenario in scenarios)
        {
            ct.ThrowIfCancellationRequested();
            var accounts = baselines.Select(baseline =>
            {
                var result = LinearAccountStressModel.Evaluate(baseline, scenario);
                return baseline.Currency.Length == 0
                    ? result with { Warnings = [.. result.Warnings, "The provider reported no account currency; this account is left out of currency totals."] }
                    : result;
            }).ToArray();
            results.Add(new MarginStressScenarioResultDto(scenario, accounts, LinearAccountStressModel.TotalByCurrency(accounts)));
        }

        return results;
    }

    private static IReadOnlyList<MarginStressProposalResultDto> EvaluateProposals(
        IReadOnlyList<MarginStressBaselineDto> baselines,
        IReadOnlyList<MarginStressProposalDto> proposals,
        IReadOnlyList<MarginStressScenarioResultDto> scenarioResults,
        CancellationToken ct)
    {
        var results = new List<MarginStressProposalResultDto>(proposals.Count);
        foreach (var proposal in proposals)
        {
            ct.ThrowIfCancellationRequested();
            var baseline = baselines.FirstOrDefault(item =>
                string.Equals(item.ProviderId, proposal.ProviderId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.AccountId, proposal.AccountId, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"Proposal '{proposal.Name}' adjusts {proposal.ProviderId}/{proposal.AccountId}, which is not among the stressed accounts.");
            try
            {
                results.Add(MarginStressProposalModel.Evaluate(baseline, proposal, scenarioResults));
            }
            catch (ArgumentException ex)
            {
                throw new ArgumentException($"Proposal '{proposal.Name}': {ex.Message}", ex);
            }
        }

        return results;
    }

    private static void VerifyProposals(
        MarginStressRunDto run,
        IReadOnlyList<MarginStressScenarioResultDto> recomputed,
        List<string> differences,
        CancellationToken ct)
    {
        if (run.Proposals is not { Count: > 0 } retained || recomputed.Count == 0)
            return;

        IReadOnlyList<MarginStressProposalResultDto> current;
        try
        {
            current = EvaluateProposals(run.Baselines, retained.Select(static p => p.Proposal).ToArray(), recomputed, ct);
        }
        catch (ArgumentException ex)
        {
            differences.Add($"The current model cannot evaluate the retained proposals: {ex.Message}");
            return;
        }

        for (var i = 0; i < retained.Count; i++)
        {
            if (!SameJson(current[i], retained[i]))
                differences.Add($"Proposal '{retained[i].Proposal.Name}': the current model gives a different hypothetical result.");
        }
    }

    private static bool HasCure(string? modelVersion)
        => int.TryParse(modelVersion, out var version) && version >= 3;

    private static IReadOnlyList<MarginStressProposalDto> NormalizeProposals(IReadOnlyList<MarginStressProposalDto>? proposals)
    {
        if (proposals is null || proposals.Count == 0)
            return [];
        if (proposals.Count > MarginStressProposalModel.MaxProposals)
            throw new InvalidDataException($"At most {MarginStressProposalModel.MaxProposals} proposals can be compared in one run.");

        var errors = proposals.SelectMany(MarginStressProposalModel.Validate).ToList();
        errors.AddRange(proposals.Where(static p => p is not null && !string.IsNullOrWhiteSpace(p.Name))
            .GroupBy(static p => p.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(static g => g.Count() > 1)
            .Select(static g => $"Proposal name '{g.Key}' is used twice."));
        if (errors.Count > 0)
            throw new InvalidDataException(string.Join(" ", errors));

        return proposals.Select(static proposal => proposal with
        {
            Name = proposal.Name.Trim(),
            ProviderId = proposal.ProviderId.Trim(),
            AccountId = proposal.AccountId.Trim(),
            Adjustments = proposal.Adjustments.Select(static a => a with { Symbol = a.Symbol?.Trim().ToUpperInvariant() }).ToArray()
        }).ToArray();
    }

    private static IReadOnlyList<MarginStressScenarioDto> NormalizeScenarios(IReadOnlyList<MarginStressScenarioDto>? scenarios)
    {
        if (scenarios is null || scenarios.Count == 0)
            throw new InvalidDataException("At least one scenario is required.");
        if (scenarios.Count > LinearAccountStressModel.MaxScenarios)
            throw new InvalidDataException($"At most {LinearAccountStressModel.MaxScenarios} scenarios can be compared in one run.");

        var errors = scenarios.SelectMany(LinearAccountStressModel.Validate).ToList();
        var names = scenarios.Where(static s => s is not null && !string.IsNullOrWhiteSpace(s.Name))
            .GroupBy(static s => s.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(static g => g.Count() > 1)
            .Select(static g => g.Key);
        errors.AddRange(names.Select(static name => $"Scenario name '{name}' is used twice."));
        if (errors.Count > 0)
            throw new InvalidDataException(string.Join(" ", errors));

        return scenarios.Select(static scenario => scenario with
        {
            Name = scenario.Name.Trim(),
            SymbolShocks = (scenario.SymbolShocks ?? [])
                .Select(static shock => shock with { Symbol = shock.Symbol.Trim() })
                .OrderBy(static shock => shock.Symbol, StringComparer.OrdinalIgnoreCase)
                .ToArray()
        }).ToArray();
    }

    private static IReadOnlyList<MarginControlAccountDto> SelectAccounts(
        IReadOnlyList<MarginControlAccountDto> accounts,
        IReadOnlyList<MarginStressAccountSelectorDto>? selectors)
    {
        if (selectors is null || selectors.Count == 0)
            return accounts;

        var selected = new List<MarginControlAccountDto>();
        foreach (var selector in selectors)
        {
            var account = accounts.FirstOrDefault(item =>
                string.Equals(item.ProviderId, selector?.ProviderId?.Trim(), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.AccountId, selector?.AccountId?.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException($"Account {selector?.ProviderId}/{selector?.AccountId} has no visible retained snapshot.");
            if (!selected.Contains(account))
                selected.Add(account);
        }

        return selected;
    }

    private async Task<(IReadOnlyList<MarginControlAccountDto> Accounts, Dictionary<string, IReadOnlyList<MarginStressRunOwner>> Owners)> ReadAccountsAsync(
        Func<MarginStressRunOwner, bool>? isAccountVisible,
        CancellationToken ct)
    {
        var source = await baselines.ReadAccountsAsync(isAccountVisible, ct).ConfigureAwait(false);
        var owners = new Dictionary<string, IReadOnlyList<MarginStressRunOwner>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in source)
            owners[Key(item.Account.ProviderId, item.Account.AccountId)] = item.Owners;
        return (source.Select(static item => item.Account).ToArray(), owners);
    }

    private static bool IsRunVisible(MarginStressRunRecord record, Func<MarginStressRunOwner, bool>? isAccountVisible)
        => isAccountVisible is null
           || (record.Owners is { Count: > 0 } && record.Owners.All(isAccountVisible));

    private static bool SameJson<T>(T left, T right)
        => JsonSerializer.Serialize(left, CompareOptions) == JsonSerializer.Serialize(right, CompareOptions);

    private static string Key(string providerId, string accountId) => $"{providerId}\u001f{accountId}";
}
