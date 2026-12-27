using Meridian.Contracts.Workstation;
using Meridian.Core.ReferenceData;
using Meridian.Execution.Sdk;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Who a retained margin snapshot belongs to: the fund account its statement was imported for
/// (null when the evidence predates that record) and the snapshot's provider and external account.
/// </summary>
public sealed record MarginEvidenceOwner(string? FundAccountId, string ProviderId, string AccountId);

/// <summary>
/// Builds the multi-account margin operator view from retained connector evidence. Provider
/// figures remain authoritative; shadow figures are transparent diagnostics only.
/// </summary>
public sealed class MarginControlCenterReadService(
    StatementCanonicalEvidenceReader evidenceReader,
    MarginCertificationStore certificationStore)
{
    private static readonly TimeSpan MaximumCertificationAge = TimeSpan.FromHours(72);

    /// <param name="isAccountVisible">
    /// Restricts the view to retained account snapshots the caller may see. It receives the fund
    /// account the evidence was imported for (null for evidence retained before that was
    /// recorded) with the snapshot's provider and external account id. Endpoints scope by the
    /// importing fund account, not by account id alone, because an external account id is only
    /// unique within its provider. <c>null</c> shows every retained account and is for trusted
    /// in-process callers only.
    /// </param>
    public async Task<MarginControlCenterDto> GetAsync(
        Func<MarginEvidenceOwner, bool>? isAccountVisible = null,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var artifacts = await evidenceReader.ListAsync(ct).ConfigureAwait(false);
        var certifications = await certificationStore.ListAsync(ct).ConfigureAwait(false);
        var latestAccounts = artifacts
            .SelectMany(envelope => (envelope.Artifact.AccountSnapshots ?? [])
                .Select(snapshot => new AccountEvidence(envelope, snapshot)))
            .Where(item => isAccountVisible is null
                || isAccountVisible(new MarginEvidenceOwner(
                    item.Envelope.Artifact.FundAccountId,
                    item.Snapshot.ProviderId,
                    item.Snapshot.AccountId)))
            .GroupBy(static item => $"{item.Snapshot.ProviderId}\u001f{item.Snapshot.AccountId}", StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.OrderByDescending(item => item.Envelope.Artifact.RetainedAtUtc).First())
            .OrderBy(static item => item.Snapshot.ProviderId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static item => item.Snapshot.AccountId, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var accounts = latestAccounts
            .Select(item => BuildAccount(item, now, certifications))
            .Select(static account => account with { CertificationReadiness = MarginCertificationReadiness.Evaluate(account) })
            .ToArray();
        var providerGroups = accounts.ToLookup(static account => account.ProviderId, StringComparer.OrdinalIgnoreCase);
        var primes = providerGroups
            .SelectMany(provider => provider
                .GroupBy(static account => CurrencyCodeCatalog.TryNormalizeRecognized(account.Currency, out var currency) ? currency : null)
                .OrderBy(static group => group.Key, StringComparer.Ordinal)
                .Select(group => new MarginControlPrimeSummaryDto(
                    ProviderId: provider.Key,
                    AccountCount: group.Count(),
                    TotalEquity: group.Key is null ? null : group.Sum(static account => account.Equity),
                    ProviderMaintenanceMargin: group.Key is null ? null : SumComplete(group.Select(static account => account.ProviderMaintenanceMargin)),
                    ProviderExcessLiquidity: group.Key is null ? null : SumComplete(group.Select(static account => account.ProviderExcessLiquidity)),
                    CriticalAccountCount: group.Count(static account => account.RiskLevel == "Critical"),
                    Currency: group.Key)))
            .ToArray();
        var alerts = accounts.SelectMany(account => BuildAlerts(account).Concat(MarginBorrowFinancing.BuildAlerts(account)))
            .OrderBy(static alert => AlertRank(alert.Severity))
            .ThenBy(static alert => alert.ProviderId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static alert => alert.AccountId, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new MarginControlCenterDto(
            GeneratedAtUtc: now,
            Accounts: accounts,
            PrimeSummaries: primes,
            Alerts: alerts,
            ProviderCount: providerGroups.Count,
            AccountCount: accounts.Length,
            ProvisionalAccountCount: accounts.Count(static account => account.SnapshotPhase == "IntradayProvisional"),
            EndOfDayCertificationCandidateCount: accounts.Count(static account => account.CertificationState == "AwaitingOperatorCertification"),
            AuthorityNote: "Provider-reported margin and restrictions are authoritative. Meridian shadow requirements are diagnostic estimates and never trigger liquidation or order routing.",
            NextAction: accounts.Length == 0
                ? "Import or schedule an Alpaca or IB Flex statement containing account and position sections."
                : alerts.Any(static alert => alert.Severity == "Critical")
                    ? "Review critical provider margin restrictions and contact the broker before changing exposure."
                    : "Review provider-versus-shadow variance, then certify eligible end-of-day account snapshots.",
            CertificationReadyAccountCount: accounts.Count(static account => account.CertificationReadiness?.CanCertify == true));
    }

    public async Task<MarginCertificationResultDto> CertifyAsync(
        MarginCertificationRequestDto request,
        string actor,
        Func<MarginEvidenceOwner, bool>? isAccountVisible = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ProviderId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.AccountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.EvidencePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (string.IsNullOrWhiteSpace(request.Note))
            throw new InvalidDataException("A certification note is required.");

        var center = await GetAsync(isAccountVisible, ct).ConfigureAwait(false);
        var account = center.Accounts.FirstOrDefault(item =>
            string.Equals(item.ProviderId, request.ProviderId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(item.AccountId, request.AccountId, StringComparison.OrdinalIgnoreCase));
        if (account is null)
            throw new KeyNotFoundException("The margin account snapshot is not available.");
        if (account.AsOf != request.AsOf || !string.Equals(account.EvidencePath, request.EvidencePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The margin snapshot changed; refresh before certifying it.");
        // Enforce the same rule the read view publishes, so a refusal here is always the reason the
        // operator was already shown. A certified snapshot is refused rather than re-stamped, which
        // keeps the original certifier, time and note as retained evidence.
        var readiness = account.CertificationReadiness ?? MarginCertificationReadiness.Evaluate(account);
        if (!readiness.CanCertify)
            throw new InvalidOperationException(readiness.Reason);

        var result = new MarginCertificationResultDto(
            ProviderId: account.ProviderId,
            AccountId: account.AccountId,
            AsOf: account.AsOf,
            EvidencePath: account.EvidencePath,
            CertifiedBy: actor.Trim(),
            CertifiedAtUtc: DateTimeOffset.UtcNow,
            Note: request.Note.Trim(),
            Status: "Certified");
        return await certificationStore.UpsertAsync(result, ct).ConfigureAwait(false);
    }

    private static MarginControlAccountDto BuildAccount(
        AccountEvidence item,
        DateTimeOffset now,
        IReadOnlyList<MarginCertificationResultDto> certifications)
    {
        var snapshot = item.Snapshot;
        var artifact = item.Envelope.Artifact;
        var records = (artifact.Records ?? [])
            .Where(record => record.Kind == StatementRecordKind.Position &&
                             string.Equals(record.Account, snapshot.AccountId, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var taxLots = (artifact.TaxLots ?? [])
            .Where(lot => string.IsNullOrWhiteSpace(lot.AccountId) ||
                          string.Equals(lot.AccountId, snapshot.AccountId, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var borrowPositions = (artifact.BorrowPositions ?? [])
            .Where(position => string.IsNullOrWhiteSpace(position.AccountId) ||
                               string.Equals(position.AccountId, snapshot.AccountId, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var activities = (artifact.ActivityEvents ?? [])
            .Where(activity => activity.Metadata?.TryGetValue("accountId", out var accountId) != true ||
                               string.Equals(accountId, snapshot.AccountId, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var shadow = BuildShadow(snapshot, records);
        var activityComplete = artifact.ActivityCursors is { Count: > 0 }
            ? artifact.ActivityCursors.All(static cursor => cursor.IsComplete)
            : (bool?)null;
        var endOfDay = snapshot.SourceAttributes?.TryGetValue("snapshotPhase", out var sourcePhase) == true
            ? string.Equals(sourcePhase, "EndOfDay", StringComparison.OrdinalIgnoreCase)
            : snapshot.AsOf.UtcDateTime.Date < now.UtcDateTime.Date;
        var evidenceStale = now - snapshot.AsOf > MaximumCertificationAge || snapshot.AsOf > now.AddMinutes(5);
        var snapshotPhase = endOfDay ? "EndOfDay" : "IntradayProvisional";
        var certification = certifications.FirstOrDefault(certificationItem =>
            string.Equals(certificationItem.ProviderId, snapshot.ProviderId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(certificationItem.AccountId, snapshot.AccountId, StringComparison.OrdinalIgnoreCase) &&
            certificationItem.AsOf == snapshot.AsOf &&
            string.Equals(certificationItem.EvidencePath, item.Envelope.RelativePath, StringComparison.OrdinalIgnoreCase));
        var certificationState = evidenceStale
            ? "StaleEvidence"
            : certification is not null
            ? "Certified"
            : activityComplete == false
            ? "IncompleteEvidence"
            : endOfDay
                ? "AwaitingOperatorCertification"
                : "ProvisionalIntraday";
        var borrowFinancing = MarginBorrowFinancing.Build(snapshot, records, borrowPositions);
        var riskLevel = ResolveRiskLevel(snapshot, activityComplete, evidenceStale);
        // A due recall needs attention but is not a provider margin deficit, so it raises a Normal
        // account to Warning and leaves Critical (which blocks certification) to the provider's own figures.
        if (riskLevel == "Normal" && borrowFinancing?.RecallsAndUnavailable.Any(static recall => recall.Urgency == "Due") == true)
            riskLevel = "Warning";

        var groups = records.ToLookup(static record => record.Symbol, StringComparer.OrdinalIgnoreCase);
        // Direct scans cost less for one or two symbols. Avoid indexing empty statements.
        var empty = taxLots.Length == 0 && activities.Length == 0 && borrowPositions.Length == 0
            ? new PositionEvidence()
            : null;
        var bySymbol = groups.Count > 2 && empty is null
            ? IndexPositionEvidence(groups, taxLots, activities, borrowPositions)
            : null;

        PositionEvidence EvidenceFor(string symbol)
        {
            if (empty is not null)
                return empty;
            if (bySymbol is not null)
                return bySymbol[symbol];

            return new PositionEvidence
            {
                Borrow = borrowPositions.FirstOrDefault(position => string.Equals(position.Symbol, symbol, StringComparison.OrdinalIgnoreCase)),
                Lots = taxLots.Count(lot => string.Equals(lot.Symbol, symbol, StringComparison.OrdinalIgnoreCase)),
                Options = activities.Count(activity => activity.Option is not null &&
                                                       string.Equals(activity.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
            };
        }

        var positionContributions = groups
            .Select(group => BuildPositionContribution(
                group.Key,
                group.Sum(static record => record.Quantity),
                // A row without a reported value is valued at quantity x price, as the shadow
                // requirement does; a row with neither stays zero and the stress model treats it as unvalued.
                group.Sum(static record => record.CashAmount != 0m ? record.CashAmount : record.Quantity * record.Price),
                ResolvePositionCurrency(group),
                snapshot.MarginRegime,
                EvidenceFor(group.Key)))
            .OrderByDescending(static contribution => Math.Abs(contribution.ShadowMaintenanceMargin))
            .ThenBy(static contribution => contribution.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new MarginControlAccountDto(
            ProviderId: snapshot.ProviderId,
            AccountId: snapshot.AccountId,
            AsOf: snapshot.AsOf,
            SnapshotPhase: snapshotPhase,
            CertificationState: certificationState,
            Currency: snapshot.Currency,
            MarginRegime: snapshot.MarginRegime.ToString(),
            Cash: snapshot.Cash,
            Equity: snapshot.Equity,
            BuyingPower: snapshot.BuyingPower,
            ProviderInitialMargin: snapshot.InitialMargin,
            ProviderMaintenanceMargin: snapshot.MaintenanceMargin,
            ProviderExcessLiquidity: snapshot.ExcessLiquidity,
            ProviderMarginLoan: snapshot.MarginLoan,
            ShadowModelName: shadow.ModelName,
            ShadowInitialMargin: shadow.InitialMargin,
            ShadowMaintenanceMargin: shadow.MaintenanceMargin,
            ShadowExcessLiquidity: shadow.MaintenanceMargin.HasValue ? snapshot.Equity - shadow.MaintenanceMargin.Value : null,
            MaintenanceVariance: snapshot.MaintenanceMargin.HasValue && shadow.MaintenanceMargin.HasValue
                ? snapshot.MaintenanceMargin.Value - shadow.MaintenanceMargin.Value
                : null,
            RiskLevel: riskLevel,
            ActivityComplete: activityComplete,
            Restrictions: snapshot.Restrictions ?? [],
            PositionContributions: positionContributions,
            OptionLifecycleEventCount: activities.Count(static activity => activity.Option is not null),
            BorrowPositionCount: borrowPositions.Length,
            TaxLotCount: taxLots.Length,
            EvidencePath: item.Envelope.RelativePath,
            CertifiedBy: certification?.CertifiedBy,
            CertifiedAtUtc: certification?.CertifiedAtUtc,
            CertificationNote: certification?.Note,
            BorrowFinancing: borrowFinancing);
    }

    private static ShadowRequirement BuildShadow(
        BrokerageAccountSnapshotDto snapshot,
        IReadOnlyList<StatementCanonicalRecord> positions)
    {
        if (snapshot.MarginRegime == BrokerageMarginRegime.Cash)
            return new ShadowRequirement("Cash account (no margin estimate)", 0m, 0m);
        if (snapshot.MarginRegime == BrokerageMarginRegime.Unknown || positions.Count == 0)
            return new ShadowRequirement("Unavailable", null, null);

        decimal initial = 0m;
        decimal maintenance = 0m;
        foreach (var position in positions)
        {
            var marketValue = position.CashAmount != 0m
                ? position.CashAmount
                : position.Quantity * position.Price;
            var absoluteValue = Math.Abs(marketValue);
            if (snapshot.MarginRegime == BrokerageMarginRegime.PortfolioMargin)
            {
                initial += absoluteValue * 0.15m;
                maintenance += absoluteValue * 0.12m;
            }
            else if (position.Quantity < 0m || marketValue < 0m)
            {
                initial += absoluteValue * 1.50m;
                maintenance += absoluteValue * 1.30m;
            }
            else
            {
                initial += absoluteValue * 0.50m;
                maintenance += absoluteValue * 0.25m;
            }
        }

        return snapshot.MarginRegime == BrokerageMarginRegime.PortfolioMargin
            ? new ShadowRequirement("Meridian simplified 15% portfolio stress estimate", initial, maintenance)
            : new ShadowRequirement("Meridian standard Reg T estimate", initial, maintenance);
    }

    private sealed class PositionEvidence
    {
        public BrokerageBorrowPositionSnapshotDto? Borrow { get; set; }
        public int Lots { get; set; }
        public int Options { get; set; }
    }

    private static Dictionary<string, PositionEvidence> IndexPositionEvidence(
        ILookup<string, StatementCanonicalRecord> groups,
        BrokerageTaxLotSnapshotDto[] lots,
        BrokerageActivityEventDto[] activities,
        BrokerageBorrowPositionSnapshotDto[] borrows)
    {
        // Limit the index to held symbols. Account totals still include all admitted evidence.
        var index = new Dictionary<string, PositionEvidence>(groups.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
            index.Add(group.Key, new PositionEvidence());

        foreach (var lot in lots)
        {
            if (lot.Symbol is not null && index.TryGetValue(lot.Symbol, out var evidence))
                evidence.Lots++;
        }

        foreach (var activity in activities)
        {
            if (activity.Option is not null && activity.Symbol is not null && index.TryGetValue(activity.Symbol, out var evidence))
                evidence.Options++;
        }

        foreach (var borrow in borrows)
        {
            // The first matching record wins even when its rate is missing.
            if (borrow.Symbol is not null && index.TryGetValue(borrow.Symbol, out var evidence))
                evidence.Borrow ??= borrow;
        }

        return index;
    }

    private static MarginPositionContributionDto BuildPositionContribution(
        string symbol,
        decimal quantity,
        decimal marketValue,
        string? currency,
        BrokerageMarginRegime regime,
        PositionEvidence evidence)
    {
        var absoluteValue = Math.Abs(marketValue);
        var (initialRate, maintenanceRate) = regime switch
        {
            BrokerageMarginRegime.Cash => (0m, 0m),
            BrokerageMarginRegime.PortfolioMargin => (0.15m, 0.12m),
            _ when quantity < 0m || marketValue < 0m => (1.50m, 1.30m),
            _ => (0.50m, 0.25m)
        };
        return new MarginPositionContributionDto(
            Symbol: symbol,
            Quantity: quantity,
            MarketValue: marketValue,
            ShadowInitialMargin: absoluteValue * initialRate,
            ShadowMaintenanceMargin: absoluteValue * maintenanceRate,
            BorrowStatus: evidence.Borrow?.Status.ToString(),
            BorrowRate: evidence.Borrow?.BorrowRate,
            TaxLotCount: evidence.Lots,
            OptionLifecycleEventCount: evidence.Options,
            SecurityId: null,
            SecurityMasterSource: "ProviderStatementSymbolUnresolved",
            Currency: currency);
    }

    private static string? ResolvePositionCurrency(IEnumerable<StatementCanonicalRecord> records)
    {
        var currencies = records
            .Select(static record => record.Currency?.Trim().ToUpperInvariant())
            .Where(static currency => !string.IsNullOrEmpty(currency))
            .Distinct(StringComparer.Ordinal)
            .Take(2)
            .ToArray();
        return currencies.Length switch
        {
            0 => null,
            1 => currencies[0],
            _ => MarginPositionCurrencies.Mixed
        };
    }

    private static string ResolveRiskLevel(
        BrokerageAccountSnapshotDto snapshot,
        bool? activityComplete,
        bool evidenceStale)
    {
        if (snapshot.AccountBlocked || snapshot.TradingBlocked == true || snapshot.ExcessLiquidity < 0m)
            return "Critical";
        if (evidenceStale || activityComplete == false || snapshot.TransfersBlocked ||
            snapshot.ExcessLiquidity is { } excess && snapshot.Equity > 0m && excess <= snapshot.Equity * 0.10m)
        {
            return "Warning";
        }
        return "Normal";
    }

    private static IEnumerable<MarginControlAlertDto> BuildAlerts(MarginControlAccountDto account)
    {
        if (account.ProviderExcessLiquidity < 0m)
        {
            yield return new MarginControlAlertDto(
                "Critical", account.ProviderId, account.AccountId, "PROVIDER_MARGIN_DEFICIT",
                $"Provider excess liquidity is {account.ProviderExcessLiquidity.Value:N2} {account.Currency}.",
                "Confirm the broker restriction and funding or exposure plan; Meridian will not liquidate automatically.");
        }
        if (account.Restrictions.Count > 0)
        {
            yield return new MarginControlAlertDto(
                account.RiskLevel == "Critical" ? "Critical" : "Warning",
                account.ProviderId, account.AccountId, "PROVIDER_RESTRICTION",
                string.Join("; ", account.Restrictions),
                "Review the provider account directly before routing orders or transfers.");
        }
        if (account.ActivityComplete == false)
        {
            yield return new MarginControlAlertDto(
                "Warning", account.ProviderId, account.AccountId, "ACTIVITY_INCOMPLETE",
                "Provider activity paging did not complete.",
                "Fetch the account again before end-of-day certification.");
        }
        if (account.CertificationState == "StaleEvidence")
        {
            yield return new MarginControlAlertDto(
                "Warning", account.ProviderId, account.AccountId, "EVIDENCE_STALE",
                "The latest account snapshot is older than the 72-hour certification window or has a future timestamp.",
                "Fetch a current provider statement before using this account in the end-of-day certification set.");
        }
        if (account.MaintenanceVariance is { } variance && account.ProviderMaintenanceMargin is { } provider &&
            Math.Abs(variance) > Math.Max(100m, Math.Abs(provider) * 0.10m))
        {
            yield return new MarginControlAlertDto(
                "Info", account.ProviderId, account.AccountId, "SHADOW_VARIANCE",
                $"Provider maintenance differs from the Meridian estimate by {variance:N2} {account.Currency}.",
                "Use the variance to investigate concentration, options, or broker-specific house charges; keep provider figures authoritative.");
        }
    }

    private static decimal? SumComplete(IEnumerable<decimal?> values)
    {
        decimal total = 0;
        foreach (var value in values)
        {
            if (!value.HasValue)
                return null;
            total += value.Value;
        }

        return total;
    }

    private static int AlertRank(string severity) => severity switch
    {
        "Critical" => 0,
        "Warning" => 1,
        _ => 2
    };

    private sealed record AccountEvidence(
        StatementCanonicalEvidenceEnvelope Envelope,
        BrokerageAccountSnapshotDto Snapshot);

    private sealed record ShadowRequirement(
        string ModelName,
        decimal? InitialMargin,
        decimal? MaintenanceMargin);
}
