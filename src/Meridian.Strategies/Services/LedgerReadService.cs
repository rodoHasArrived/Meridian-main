using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Strategies.Models;

namespace Meridian.Strategies.Services;

/// <summary>
/// Builds workstation-facing ledger read models from recorded run results.
/// </summary>
public sealed class LedgerReadService
{
    public const string LedgerSeam = "ledger";
    private readonly ISecurityReferenceLookup? _securityReferenceLookup;

    public LedgerReadService()
    {
    }

    public LedgerReadService(ISecurityReferenceLookup securityReferenceLookup)
    {
        _securityReferenceLookup = securityReferenceLookup ?? throw new ArgumentNullException(nameof(securityReferenceLookup));
    }

    public LedgerSummary? BuildSummary(StrategyRunEntry entry)
        => BuildBaseSummary(entry, asOf: null, postedLedger: null);

    public LedgerSummary? BuildSummary(StrategyRunEntry entry, DateTimeOffset asOf)
        => BuildBaseSummary(entry, asOf, postedLedger: null);

    public Task<LedgerSummary?> BuildSummaryAsync(StrategyRunEntry entry, CancellationToken ct = default)
        => BuildSummaryAsync(entry, ct, postedLedger: null);

    public Task<LedgerSummary?> BuildSummaryAsync(StrategyRunEntry entry, CancellationToken ct,
        IReadOnlyLedger? postedLedger, IChartOfAccounts? postingChart = null)
        => BuildSummaryCoreAsync(entry, asOf: null, ct, postedLedger, postingChart);

    public Task<LedgerSummary?> BuildSummaryAsync(StrategyRunEntry entry, DateTimeOffset asOf, CancellationToken ct = default)
        => BuildSummaryCoreAsync(entry, asOf, ct, postedLedger: null);

    public Task<LedgerSummary?> BuildSummaryAsync(StrategyRunEntry entry, DateTimeOffset asOf,
        CancellationToken ct, IReadOnlyLedger? postedLedger, IChartOfAccounts? postingChart = null)
        => BuildSummaryCoreAsync(entry, asOf, ct, postedLedger, postingChart);

    private async Task<LedgerSummary?> BuildSummaryCoreAsync(StrategyRunEntry entry, DateTimeOffset? asOf,
        CancellationToken ct, IReadOnlyLedger? postedLedger, IChartOfAccounts? postingChart = null)
    {
        var summary = BuildBaseSummary(entry, asOf, postedLedger, postingChart);
        if (summary is null || _securityReferenceLookup is null || summary.TrialBalance.Count == 0)
        {
            return summary;
        }

        var requests = BuildLookupRequests(entry, summary.TrialBalance, postedLedger, asOf, summary.AccountingPositions);
        var lookup = await ResolveSecuritiesAsync(requests, ct).ConfigureAwait(false);

        var trialBalance = summary.TrialBalance
            .Select(line => line with
            {
                Security = line.Symbol is not null
                    ? lookup.GetValueOrDefault(ComposeLineKey(line.Symbol, line.FinancialAccountId))
                    : null
            })
            .ToArray();

        var resolvedCount = lookup.Values.Count(static value => value is not null);
        var missingCount = lookup.Count - resolvedCount;

        return summary with
        {
            TrialBalance = trialBalance,
            SecurityResolvedCount = resolvedCount,
            SecurityMissingCount = missingCount
        };
    }

    public IReadOnlyList<StrategyRunContinuityWarning> BuildContinuityWarnings(string runId, LedgerSummary? summary)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        if (summary is not null)
        {
            return Array.Empty<StrategyRunContinuityWarning>();
        }

        return
        [
            new StrategyRunContinuityWarning(
                Code: "missing-ledger",
                Severity: StrategyRunContinuityWarningSeverity.Warning,
                Message: "Run does not have a shared ledger summary yet.",
                SourceSeam: LedgerSeam)
        ];
    }

    private static LedgerSummary? BuildBaseSummary(StrategyRunEntry entry, DateTimeOffset? asOf,
        IReadOnlyLedger? postedLedger, IChartOfAccounts? selectedPostingChart = null)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var ledger = postedLedger ?? entry.Metrics?.Ledger;
        if (ledger is null)
        {
            return null;
        }

        var postingChart = selectedPostingChart ?? (ledger as Meridian.Ledger.Ledger)?.Policy?.Chart;

        // Reuse the ledger's validation and normal-balance rules for an inclusive economic-time
        // cut. Never mutate the retained run ledger or mix final balances with historical journal.
        if (asOf.HasValue)
        {
            var historicalLedger = new Meridian.Ledger.Ledger();
            foreach (var posting in ledger.Journal.Where(item => item.Timestamp <= asOf.Value))
                historicalLedger.Post(posting);
            ledger = historicalLedger;
        }

        var scope = StrategyRunScopeMetadataResolver.Resolve(entry);

        var journal = ledger.Journal
            .OrderByDescending(static item => item.Timestamp)
            .Select(item => new LedgerJournalLine(
                JournalEntryId: item.JournalEntryId,
                Timestamp: item.Timestamp,
                Description: item.Description,
                TotalDebits: item.Lines.Sum(static line => line.Debit),
                TotalCredits: item.Lines.Sum(static line => line.Credit),
                LineCount: item.Lines.Count,
                AccountScopeId: scope.AccountId,
                AccountScopeDisplayName: scope.AccountDisplayName,
                EntityScopeId: scope.EntityId,
                EntityScopeDisplayName: scope.EntityDisplayName,
                SleeveScopeId: scope.SleeveId,
                SleeveScopeDisplayName: scope.SleeveDisplayName,
                VehicleScopeId: scope.VehicleId,
                VehicleScopeDisplayName: scope.VehicleDisplayName,
                Dimensions: BuildDimensions(scope, scope.AccountId)))
            .ToArray();

        var accountSummaries = ledger.SummarizeAccounts()
            .OrderBy(static summary => summary.Account.AccountType)
            .ThenBy(static summary => summary.Account.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var trialBalance = accountSummaries
            .Select(summary => new LedgerTrialBalanceLine(
                AccountName: summary.Account.Name,
                AccountType: summary.Account.AccountType.ToString(),
                Symbol: summary.Account.Symbol,
                FinancialAccountId: summary.Account.FinancialAccountId,
                Balance: summary.Balance,
                EntryCount: summary.EntryCount,
                AccountScopeId: string.IsNullOrWhiteSpace(scope.AccountId) ? summary.Account.FinancialAccountId : scope.AccountId,
                AccountScopeDisplayName: scope.AccountDisplayName,
                EntityScopeId: scope.EntityId,
                EntityScopeDisplayName: scope.EntityDisplayName,
                SleeveScopeId: scope.SleeveId,
                SleeveScopeDisplayName: scope.SleeveDisplayName,
                VehicleScopeId: scope.VehicleId,
                VehicleScopeDisplayName: scope.VehicleDisplayName,
                Dimensions: BuildDimensions(
                    scope,
                    string.IsNullOrWhiteSpace(scope.AccountId) ? summary.Account.FinancialAccountId : scope.AccountId)))
            .ToArray();

        return new LedgerSummary(
            LedgerReference: entry.LedgerReference ?? entry.RunId,
            RunId: entry.RunId,
            AsOf: asOf ?? entry.EndedAt ?? entry.StartedAt,
            JournalEntryCount: ledger.Journal.Count,
            LedgerEntryCount: accountSummaries.Sum(static summary => summary.EntryCount),
            AssetBalance: SumBalance(accountSummaries, LedgerAccountType.Asset),
            LiabilityBalance: SumBalance(accountSummaries, LedgerAccountType.Liability),
            EquityBalance: SumBalance(accountSummaries, LedgerAccountType.Equity),
            RevenueBalance: SumBalance(accountSummaries, LedgerAccountType.Revenue),
            ExpenseBalance: SumBalance(accountSummaries, LedgerAccountType.Expense),
            TrialBalance: trialBalance,
            Journal: journal,
            AccountScopeId: scope.AccountId,
            AccountScopeDisplayName: scope.AccountDisplayName,
            EntityScopeId: scope.EntityId,
            EntityScopeDisplayName: scope.EntityDisplayName,
            SleeveScopeId: scope.SleeveId,
            SleeveScopeDisplayName: scope.SleeveDisplayName,
            VehicleScopeId: scope.VehicleId,
            VehicleScopeDisplayName: scope.VehicleDisplayName,
            Dimensions: BuildDimensions(scope, scope.AccountId))
        {
            AccountingPositions = StrategyPositionAccountingProjector.Project(ledger,
                (entry.Metrics?.CashFlows ?? []).OfType<Meridian.Backtesting.Sdk.AssetEventCashFlow>()
                    .Where(flow => !asOf.HasValue || flow.Timestamp <= asOf.Value).ToArray(),
                postingChart),
            HasUnresolvedValuation = ledger.Journal.Any(StrategyPositionAccountingProjector.IsValuation),
            HistoricalCostNetAssets = ledger.Journal.Any(StrategyPositionAccountingProjector.IsValuation) ? null
                : SumBalance(accountSummaries, LedgerAccountType.Asset) - SumBalance(accountSummaries, LedgerAccountType.Liability)
        };
    }

    private static LedgerDimensionSetDto BuildDimensions(StrategyRunScopeMetadata scope, string? accountId) =>
        new(
            FundId: scope.FundId,
            EntityId: scope.EntityId,
            SleeveId: scope.SleeveId,
            StrategyId: scope.StrategyId,
            PortfolioId: scope.PortfolioId,
            BookId: scope.BookId,
            AccountId: accountId,
            OrganizationId: scope.OrganizationId,
            CustomerId: scope.CustomerId,
            VendorId: scope.VendorId,
            ProjectId: scope.ProjectId,
            ExternalGlDimensions: scope.ExternalGlDimensions);

    private static decimal SumBalance(
        IEnumerable<LedgerAccountSummary> summaries,
        LedgerAccountType accountType)
        => summaries
            .Where(summary => summary.Account.AccountType == accountType)
            .Sum(static summary => summary.Balance);

    private static IReadOnlyDictionary<string, SecurityReferenceLookupRequest> BuildLookupRequests(
        StrategyRunEntry entry,
        IReadOnlyList<LedgerTrialBalanceLine> trialBalance,
        IReadOnlyLedger? postedLedger = null,
        DateTimeOffset? asOf = null,
        IReadOnlyList<StrategyPositionAccountingEvidence>? accountingPositions = null)
    {
        var metadataByKey = (postedLedger ?? entry.Metrics?.Ledger)?.Journal
            .Where(item => !asOf.HasValue || item.Timestamp <= asOf.Value)
            .Where(static item => !string.IsNullOrWhiteSpace(item.Metadata.Symbol))
            .GroupBy(
                static item => ComposeLineKey(item.Metadata.Symbol!, item.Metadata.FinancialAccountId),
                StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                static group => group.Key,
                static group =>
                {
                    var securityIds = group
                        .Select(static item => item.Metadata.SecurityId)
                        .Where(static id => id.HasValue)
                        .Select(static id => id!.Value)
                        .Distinct()
                        .ToArray();
                    var native = group.Any(static item => item.Metadata.Tags?.ContainsKey(SecurityTradePositionEvidence.VersionTag) == true);
                    var nativeIds = group.Where(static item => item.Metadata.Tags?.ContainsKey(SecurityTradePositionEvidence.VersionTag) == true)
                        .Select(static item => item.Metadata.SecurityId).Distinct().ToArray();
                    var venues = group
                        .Select(static item => item.Metadata.Institution)
                        .Where(static venue => !string.IsNullOrWhiteSpace(venue))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();

                    return (
                        SecurityId: native ? nativeIds.Length == 1 && nativeIds[0] != Guid.Empty ? nativeIds[0] : null
                            : securityIds.Length == 1 ? securityIds[0] : (Guid?)null,
                        HasRetainedIdentityAuthority: native,
                        Venue: venues.Length == 1 ? venues[0] : null);
                },
                StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, (Guid? SecurityId, bool HasRetainedIdentityAuthority, string? Venue)>(StringComparer.OrdinalIgnoreCase);

        // Group the accounting positions by line key once, on first use, instead of composing a key
        // for every position against every trial-balance line. Groups keep position order.
        ILookup<string, StrategyPositionAccountingEvidence>? positionsByKey = null;

        return trialBalance
            .Where(static line => !string.IsNullOrWhiteSpace(line.Symbol))
            .GroupBy(static line => ComposeLineKey(line.Symbol!, line.FinancialAccountId), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                static group => group.Key,
                group =>
                {
                    var representative = group.First();
                    var key = group.Key;
                    var meta = metadataByKey.GetValueOrDefault(key);
                    positionsByKey ??= (accountingPositions ?? []).ToLookup(
                        static position => ComposeLineKey(position.Symbol, position.FinancialAccountId),
                        StringComparer.OrdinalIgnoreCase);
                    var ids = positionsByKey[key]
                        .Select(static position => position.SecurityId).Distinct().ToArray();
                    return new SecurityReferenceLookupRequest(
                        SecurityId: meta.HasRetainedIdentityAuthority && ids.Length > 0
                            ? ids.Length == 1 && ids[0] != Guid.Empty ? ids[0] : null : meta.SecurityId,
                        IdentifierKind: SecurityIdentifierKind.Ticker.ToString(),
                        IdentifierValue: representative.Symbol,
                        Symbol: representative.Symbol,
                        Venue: meta.Venue ?? representative.FinancialAccountId,
                        Source: meta.HasRetainedIdentityAuthority ? "native-ledger-accounting"
                            : meta.SecurityId is null ? "ledger-trial-balance" : "ledger-journal-metadata");
                },
                StringComparer.OrdinalIgnoreCase);
    }

    private async Task<Dictionary<string, WorkstationSecurityReference?>> ResolveSecuritiesAsync(
        IReadOnlyDictionary<string, SecurityReferenceLookupRequest> requests,
        CancellationToken ct)
    {
        var lookup = new Dictionary<string, WorkstationSecurityReference?>(StringComparer.OrdinalIgnoreCase);
        if (_securityReferenceLookup is null)
        {
            return lookup;
        }

        // Read current Security Master rows for each bounded group of identities in one batch when the
        // lookup supports it, instead of one read per trial-balance line. Each request is still
        // validated individually; a missing prepared row takes the same identifier fallback.
        foreach (var group in requests.Chunk(ICurrentSecurityBatchReader.MaxBatchSize))
        {
            ct.ThrowIfCancellationRequested();
            var resolver = _securityReferenceLookup;
            if (resolver is IBatchSecurityReferenceLookup batch)
            {
                var ids = group.Select(static pair => pair.Value.SecurityId).OfType<Guid>().Distinct().ToArray();
                if (ids.Length > 1)
                    resolver = await batch.PrepareAsync(ids, ct).ConfigureAwait(false);
            }

            foreach (var (key, request) in group)
            {
                var native = request.Source == "native-ledger-accounting";
                var resolved = native && request.SecurityId is null ? null
                    : await resolver.GetByCanonicalAsync(request, ct).ConfigureAwait(false);
                if (native && resolved?.SecurityId != request.SecurityId)
                    resolved = null;
                if (!native && resolved is null && request.Symbol is not null)
                    resolved = await resolver.GetBySymbolAsync(request.Symbol, ct).ConfigureAwait(false);

                lookup[key] = resolved is null
                    ? null
                    : resolved with
                    {
                        LookupSource = request.Source,
                        LookupPath = resolved.LookupPath ?? (request.SecurityId is null ? "symbol" : "security-id")
                    };
            }
        }

        return lookup;
    }

    private static string ComposeLineKey(string symbol, string? financialAccountId)
        => string.IsNullOrWhiteSpace(financialAccountId)
            ? symbol.Trim()
            : $"{symbol.Trim()}::{financialAccountId.Trim()}";
}
