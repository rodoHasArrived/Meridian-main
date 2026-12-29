using System.Globalization;
using System.Text;
using Meridian.Application.Accounting;
using Meridian.Contracts.Catalog;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Ledger;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// One explicit durable run/account position-snapshot scope. Accounting ownership is inherited
/// from the immutable schedule identity and must match the retained snapshot exactly.
/// </summary>
public sealed record DailyValuationPositionSnapshotScope(string RunId, string AccountId);

/// <summary>Fail-closed result of resolving the positions for one valuation run.</summary>
public sealed record DailyValuationPositionResolution(
    IReadOnlyList<MarkToMarketPosition> Positions,
    IReadOnlyList<OperationsEvidenceLinkDto> EvidenceLinks,
    IReadOnlyList<string> Blockers)
{
    public bool IsReady => Blockers.Count == 0;

    /// <summary>Marks of sold holdings that could not be released. They need review but do not block the run.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>
/// Resolves positions as of the valuation cutoff from explicitly named durable snapshots, or from an explicitly
/// time-stamped static override. Only a held position with a retained security id may price
/// after retirement. The original id continues to own the carrying value after a merge.
/// </summary>
public sealed class DailyValuationPositionService
{
    private readonly IPositionSnapshotStore? _snapshotStore;
    private readonly ICanonicalSymbolRegistry? _symbolRegistry;
    private readonly ISecurityMasterQueryService? _securityMaster;
    private readonly ILedgerJournalStore? _ledger;
    private readonly ISecurityMasterRedirectReader? _redirects;

    public DailyValuationPositionService(
        IPositionSnapshotStore? snapshotStore,
        ICanonicalSymbolRegistry? symbolRegistry,
        ISecurityMasterQueryService? securityMaster,
        ILedgerJournalStore? ledger = null,
        ISecurityMasterRedirectStore? redirects = null)
    {
        _snapshotStore = snapshotStore;
        _symbolRegistry = symbolRegistry;
        _securityMaster = securityMaster;
        _ledger = ledger;
        _redirects = redirects ?? securityMaster as ISecurityMasterRedirectReader;
    }

    public async Task<DailyValuationPositionResolution> ResolveConfiguredAsync(
        DailyValuationScheduleWorkItem workItem,
        DateTimeOffset valuationAsOfUtc,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        valuationAsOfUtc = valuationAsOfUtc.ToUniversalTime();

        if (workItem.PositionSnapshotScopes.Count > 0 && workItem.UseStaticPositionOverride)
        {
            return Blocked("Daily valuation cannot combine durable position snapshots with a static position override.");
        }

        if (workItem.PositionSnapshotScopes.Count > 0)
        {
            if (_snapshotStore is null)
            {
                return Blocked("Durable position snapshots are configured, but the position snapshot store is unavailable.");
            }

            var ownerScope = BuildOwnerScope(workItem);
            if (ownerScope is null)
            {
                return Blocked(
                    "Durable position snapshots require tenant, company, fund profile, ledger book, and entity ownership on the valuation schedule.");
            }

            var positions = new List<MarkToMarketPosition>();
            var evidence = new List<OperationsEvidenceLinkDto>();
            var blockers = new List<string>();
            foreach (var scope in workItem.PositionSnapshotScopes)
            {
                ct.ThrowIfCancellationRequested();
                AccountSnapshotRecord? snapshot = null;
                await foreach (var retained in _snapshotStore
                                   .GetSnapshotHistoryAsync(
                                       scope.RunId,
                                       scope.AccountId,
                                       ownerScope,
                                       DateTimeOffset.MinValue,
                                       valuationAsOfUtc,
                                       ct)
                                   .ConfigureAwait(false))
                {
                    if (retained.AsOf <= valuationAsOfUtc &&
                        (snapshot is null || retained.AsOf > snapshot.AsOf))
                    {
                        snapshot = retained;
                    }
                }

                if (snapshot is null)
                {
                    blockers.Add(
                        $"No durable position snapshot exists at or before the valuation timestamp for run '{scope.RunId}' and account '{scope.AccountId}'.");
                    continue;
                }

                if (!string.Equals(snapshot.RunId?.Trim(), scope.RunId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(snapshot.AccountId?.Trim(), scope.AccountId, StringComparison.OrdinalIgnoreCase))
                {
                    blockers.Add(
                        $"Position snapshot store returned scope '{snapshot.RunId}/{snapshot.AccountId}' for requested scope '{scope.RunId}/{scope.AccountId}'.");
                    continue;
                }

                if (!IsOwnedBy(snapshot, ownerScope))
                {
                    blockers.Add(
                        $"Position snapshot '{scope.RunId}/{scope.AccountId}' does not match the valuation schedule's immutable tenant/company/fund/book/entity ownership.");
                    continue;
                }

                var freshnessBlocker = ValidateFreshness(
                    snapshot.AsOf,
                    valuationAsOfUtc,
                    workItem.MaximumPositionAgeDays,
                    $"Position snapshot '{scope.RunId}/{scope.AccountId}'");
                if (freshnessBlocker is not null)
                {
                    blockers.Add(freshnessBlocker);
                    continue;
                }

                evidence.Add(new OperationsEvidenceLinkDto(
                    $"daily-valuation-position:{workItem.ScheduleId}:{scope.RunId}:{scope.AccountId}",
                    "Durable portfolio position snapshot",
                    BuildSnapshotEvidenceRoute(scope, snapshot.AsOf),
                    "position-snapshot-store",
                    snapshot.AsOf));
                positions.AddRange(snapshot.Positions
                    .Where(static position => position.Quantity != 0m)
                    .Select(position => new MarkToMarketPosition(
                        position.Symbol,
                        position.Quantity,
                        position.CostBasis,
                        scope.AccountId,
                        SecurityId: position.SecurityId)));
            }

            if (blockers.Count > 0)
            {
                return new DailyValuationPositionResolution([], evidence, blockers);
            }

            // A complete provider snapshot with no open positions is affirmative accounting
            // evidence, not missing data. Unless a sold holding still has a mark to release, the
            // scheduler records a no-adjustment outcome without invoking the mark projector, which
            // correctly requires at least one position.
            var held = positions.Count == 0
                ? new DailyValuationPositionResolution([], evidence, [])
                : await ResolveSecurityMasterAsync(positions, workItem.Currency, valuationAsOfUtc, evidence, ct, retainedHolding: true)
                    .ConfigureAwait(false);
            return held.IsReady && _ledger is not null
                ? await AddClosedPositionMarksAsync(_ledger, held, workItem, valuationAsOfUtc, ct).ConfigureAwait(false)
                : held;
        }

        if (!workItem.UseStaticPositionOverride)
        {
            return Blocked(
                "No fresh durable position-snapshot scope is configured. Static positions require an explicit, time-stamped override.");
        }

        if (!workItem.StaticPositionsAsOfUtc.HasValue)
        {
            return Blocked("The static position override is missing its as-of timestamp.");
        }

        var overrideFreshnessBlocker = ValidateFreshness(
            workItem.StaticPositionsAsOfUtc.Value,
            valuationAsOfUtc,
            workItem.MaximumPositionAgeDays,
            "Static position override");
        if (overrideFreshnessBlocker is not null)
        {
            return Blocked(overrideFreshnessBlocker);
        }

        if (workItem.Positions.Count == 0)
        {
            return Blocked("The explicit static position override contains no open positions.");
        }

        // Only the ledger can show that a sold holding has no cost left to write off.
        if (workItem.Positions.FirstOrDefault(static position => position.Quantity == 0m) is { } empty)
        {
            return Blocked($"The static position override lists '{empty.Symbol}' with a quantity of zero. Remove it, or use position snapshots to release the mark of a sold holding.");
        }

        var actualHash = ComputeStaticPositionHash(workItem.Positions);
        if (string.IsNullOrWhiteSpace(workItem.StaticPositionHash) ||
            !string.Equals(actualHash, workItem.StaticPositionHash, StringComparison.OrdinalIgnoreCase))
        {
            return Blocked("The static position override hash does not match the retained configured positions.");
        }

        var staticEvidence = new OperationsEvidenceLinkDto(
            $"daily-valuation-position:{workItem.ScheduleId}:static-override",
            "Explicit static position override",
            $"evidence://daily-valuation/position-override/{Uri.EscapeDataString(workItem.ScheduleId)}/{actualHash}",
            "daily-valuation-scheduler",
            workItem.StaticPositionsAsOfUtc.Value.ToUniversalTime());
        return await ResolveSecurityMasterAsync(
                workItem.Positions,
                workItem.Currency,
                valuationAsOfUtc,
                [staticEvidence],
                ct)
            .ConfigureAwait(false);
    }

    private async Task<DailyValuationPositionResolution> AddClosedPositionMarksAsync(
        ILedgerJournalStore ledger,
        DailyValuationPositionResolution held,
        DailyValuationScheduleWorkItem workItem,
        DateTimeOffset valuationAsOfUtc,
        CancellationToken ct)
    {
        var closed = await ClosedPositionMarkReader.ReadAsync(ledger, workItem, held.Positions, valuationAsOfUtc, ct)
            .ConfigureAwait(false);
        var positions = held.Positions.ToList();
        var notes = closed.Notes.ToList();
        foreach (var position in closed.Positions)
        {
            // A sold security may since have been retired. That must not stop held positions from
            // being valued, so it is reported instead of blocking the run.
            var resolved = await ResolveSecurityMasterAsync([position], workItem.Currency, valuationAsOfUtc, [], ct)
                .ConfigureAwait(false);
            if (resolved.IsReady)
                positions.AddRange(resolved.Positions);
            else
                notes.AddRange(resolved.Blockers.Select(blocker => $"The mark of a sold holding was not released: {blocker}"));
        }

        return held with { Positions = positions, Notes = notes };
    }

    public Task<DailyValuationPositionResolution> ResolveAdHocAsync(
        IReadOnlyList<MarkToMarketPosition> positions,
        string baseCurrency,
        DateTimeOffset valuationAsOfUtc,
        CancellationToken ct = default)
        => ResolveSecurityMasterAsync(positions, baseCurrency, valuationAsOfUtc.ToUniversalTime(), [], ct);

    /// <summary>
    /// Returns whether this process has the dependencies required by one retained schedule.
    /// Scheduler hosts use this before claiming due work so an optional desktop composition
    /// cannot turn a healthy retained schedule into a durable Blocked state.
    /// </summary>
    public bool CanResolveConfigured(DailyValuationScheduleWorkItem workItem)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        if (_symbolRegistry is null || _securityMaster is null)
            return false;

        return workItem.PositionSnapshotScopes.Count == 0 || _snapshotStore is not null;
    }

    public static string ComputeStaticPositionHash(IReadOnlyList<MarkToMarketPosition> positions)
    {
        ArgumentNullException.ThrowIfNull(positions);
        var canonical = positions
            .Select(static position => string.Join(
                '|',
                position.SecurityId?.ToString("N") ?? "-",
                position.Symbol?.Trim().ToUpperInvariant() ?? string.Empty,
                position.FinancialAccountId?.Trim() ?? "-",
                position.InstrumentType?.Trim().ToUpperInvariant() ?? "-",
                position.Quantity.ToString(CultureInfo.InvariantCulture),
                position.CostPrice.ToString(CultureInfo.InvariantCulture)))
            .OrderBy(static value => value, StringComparer.Ordinal)
            .ToArray();
        return Sha256Digest.ComputeUtf8(string.Join('\n', canonical));
    }

    private async Task<DailyValuationPositionResolution> ResolveSecurityMasterAsync(
        IReadOnlyList<MarkToMarketPosition> positions,
        string baseCurrency,
        DateTimeOffset valuationAsOfUtc,
        IReadOnlyList<OperationsEvidenceLinkDto> evidence,
        CancellationToken ct,
        bool retainedHolding = false)
    {
        if (positions.Count == 0)
        {
            return new DailyValuationPositionResolution([], evidence, ["No open positions are available for daily valuation."]);
        }

        if (_symbolRegistry is null || _securityMaster is null)
        {
            return new DailyValuationPositionResolution(
                [],
                evidence,
                ["Daily valuation requires the canonical symbol registry and authoritative Security Master query service."]);
        }

        var normalizedCurrency = RequireText(baseCurrency, nameof(baseCurrency)).ToUpperInvariant();
        var resolved = new List<MarkToMarketPosition>(positions.Count);
        var blockers = new List<string>();
        foreach (var position in positions)
        {
            ct.ThrowIfCancellationRequested();
            var symbol = position.Symbol?.Trim().ToUpperInvariant();
            SecurityDetailDto? pricingRecord = null;
            if (position.SecurityId is { } heldSecurityId && heldSecurityId != Guid.Empty)
            {
                // Keyed by SecurityId (review Priority 2 step 4): the provider edge needs the ticker
                // in force on the valuation date, which differs from the captured one after a rename.
                // A security that never carries a ticker (ISIN- or CUSIP-only) keeps its captured
                // canonical symbol; one whose tickers have all lapsed fails closed.
                pricingRecord = await _securityMaster.GetRecordedByIdAsOfAsync(heldSecurityId, valuationAsOfUtc, ct).ConfigureAwait(false);
                if (pricingRecord is null || pricingRecord.SecurityId != heldSecurityId)
                {
                    blockers.Add($"Security Master id '{heldSecurityId:D}' has no authoritative as-of record at {valuationAsOfUtc:O}.");
                    continue;
                }
                if (retainedHolding && pricingRecord.Status == SecurityStatusDto.Inactive && _redirects is not null)
                {
                    pricingRecord = await ResolvePricingSurvivorAsync(pricingRecord, valuationAsOfUtc, ct).ConfigureAwait(false);
                    if (pricingRecord is null)
                    {
                        blockers.Add($"The pricing survivor of '{heldSecurityId:D}' could not be verified at {valuationAsOfUtc:O}.");
                        continue;
                    }
                }
                var (hasTickers, eraSymbol) = ResolveEraTicker(pricingRecord, valuationAsOfUtc);
                if (hasTickers && eraSymbol is null)
                {
                    blockers.Add($"Security Master record '{heldSecurityId:D}' (captured as '{symbol}') has no ticker in force at {valuationAsOfUtc:O} to price it by.");
                    continue;
                }

                symbol = eraSymbol ?? symbol;
            }

            if (string.IsNullOrWhiteSpace(symbol))
            {
                blockers.Add("A configured position is missing its canonical symbol.");
                continue;
            }

            var definition = _symbolRegistry.GetDefinition(symbol);
            // The registry withdraws names for inactive records. A dated, keyed holding may
            // still be priced under its own ticker when the complete claim set proves sole
            // ownership. An ambiguous definition, alias-only match or recycled name blocks.
            Guid? verifiedOwner = definition?.SecurityId;
            if (definition is null && retainedHolding && pricingRecord is { Status: SecurityStatusDto.Inactive }
                && ResolveEraTicker(pricingRecord, valuationAsOfUtc).Item2 == symbol)
            {
                var claims = await _securityMaster.FindTickerOwnersAsync(symbol, valuationAsOfUtc, valuationAsOfUtc, ct)
                    .ConfigureAwait(false);
                if (claims is [{ IsActive: false } owner] && owner.SecurityId == pricingRecord.SecurityId)
                    verifiedOwner = owner.SecurityId;
            }
            if (verifiedOwner is not { } securityId || securityId == Guid.Empty)
            {
                blockers.Add($"Position symbol '{symbol}' is unresolved or ambiguous in the canonical symbol registry.");
                continue;
            }

            if (position.SecurityId.HasValue && (pricingRecord?.SecurityId ?? position.SecurityId) != securityId)
            {
                blockers.Add($"Position symbol '{symbol}' supplied Security Master id '{position.SecurityId:D}', but the canonical registry resolved '{securityId:D}'.");
                continue;
            }

            var security = pricingRecord ?? await _securityMaster
                .GetRecordedByIdAsOfAsync(securityId, valuationAsOfUtc, ct)
                .ConfigureAwait(false);
            if (security is null)
            {
                blockers.Add($"Position symbol '{symbol}' resolved to Security Master id '{securityId:D}', but no authoritative as-of record exists at {valuationAsOfUtc:O}.");
                continue;
            }

            if (security.Status != SecurityStatusDto.Active
                && !(retainedHolding && security.Status == SecurityStatusDto.Inactive && pricingRecord is not null))
            {
                blockers.Add($"Position symbol '{symbol}' resolves to {security.Status} Security Master record '{securityId:D}'.");
                continue;
            }

            var canonical = definition?.Canonical ?? symbol;
            if (!SecurityContainsSymbol(security, canonical, symbol))
            {
                blockers.Add($"Position symbol '{symbol}' does not match authoritative Security Master record '{securityId:D}'.");
                continue;
            }

            if (!string.Equals(security.Currency?.Trim(), normalizedCurrency, StringComparison.OrdinalIgnoreCase))
            {
                blockers.Add($"Position symbol '{symbol}' is denominated in '{security.Currency}', not valuation base currency '{normalizedCurrency}'; configure governed FX translation before posting.");
                continue;
            }

            if (!string.IsNullOrWhiteSpace(definition?.Currency) &&
                !string.Equals(definition.Currency.Trim(), normalizedCurrency, StringComparison.OrdinalIgnoreCase))
            {
                blockers.Add($"Canonical symbol '{definition.Canonical}' is denominated in '{definition.Currency}', not valuation base currency '{normalizedCurrency}'.");
                continue;
            }

            resolved.Add(position with
            {
                Symbol = canonical.Trim().ToUpperInvariant(),
                InstrumentType = security.AssetClass,
                SecurityId = position.SecurityId ?? securityId,
                ContractMultiplier = RecordedMultiplier(security)
            });
        }

        var duplicate = resolved
            .GroupBy(static position => MarkToMarketCarryingValueKey.FromPosition(position))
            .FirstOrDefault(static group => group.Count() > 1);
        if (duplicate is not null)
        {
            blockers.Add($"Position sources contain duplicate security/account scope '{duplicate.Key.Symbol}/{duplicate.Key.FinancialAccountId ?? "unscoped"}'; reconcile the scopes before valuation.");
        }

        return blockers.Count > 0
            ? new DailyValuationPositionResolution([], evidence, blockers)
            : new DailyValuationPositionResolution(resolved, evidence, []);
    }

    /// <summary>The contract size or multiplier the record states; null when its class has none or the record omits it.</summary>
    private static decimal? RecordedMultiplier(SecurityDetailDto security)
        => SecurityAssetClassCatalog.TryGet(security.AssetClass, out var descriptor) && descriptor.LotMultiplierTermKey is not null
            && LotQuantity.TryFor(security.AssetClass, 1m, security.AssetSpecificTerms, out var lot, out _)
                ? lot.Multiplier : null;

    private async Task<SecurityDetailDto?> ResolvePricingSurvivorAsync(
        SecurityDetailDto source, DateTimeOffset asOfUtc, CancellationToken ct)
    {
        var current = source;
        var visited = new HashSet<Guid> { source.SecurityId };
        while (current.Status == SecurityStatusDto.Inactive)
        {
            var redirect = await _redirects!.GetAsync(current.SecurityId, ct).ConfigureAwait(false);
            if (redirect is null || redirect.MergedAt > asOfUtc)
                break;
            if (redirect.RetiredSecurityId != current.SecurityId || !visited.Add(redirect.SurvivorSecurityId)
                || visited.Count > ISecurityMasterRedirectStore.MaxRedirectDepth)
                return null;
            var next = await _securityMaster!.GetRecordedByIdAsOfAsync(redirect.SurvivorSecurityId, asOfUtc, ct).ConfigureAwait(false);
            if (next is null || next.SecurityId != redirect.SurvivorSecurityId
                || !string.Equals(source.Currency, next.Currency, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(source.AssetClass, next.AssetClass, StringComparison.OrdinalIgnoreCase))
                return null;
            current = next;
        }
        return current;
    }

    /// <summary>The security's ticker in force at <paramref name="asOfUtc"/>, preferring the primary one.</summary>
    private static (bool HasTickers, string? EraTicker) ResolveEraTicker(SecurityDetailDto security, DateTimeOffset asOfUtc)
    {
        var tickers = security.Identifiers.Where(static identifier => identifier.Kind == SecurityIdentifierKind.Ticker).ToArray();
        var inForce = tickers
            .Where(identifier => identifier.ValidFrom <= asOfUtc && (identifier.ValidTo is null || identifier.ValidTo > asOfUtc))
            .OrderByDescending(static identifier => identifier.IsPrimary)
            .Select(static identifier => identifier.Value.Trim().ToUpperInvariant())
            .FirstOrDefault();
        return (tickers.Length > 0, inForce);
    }

    private static string? ValidateFreshness(
        DateTimeOffset sourceAsOfUtc,
        DateTimeOffset valuationAsOfUtc,
        int maximumAgeDays,
        string label)
    {
        sourceAsOfUtc = sourceAsOfUtc.ToUniversalTime();
        if (sourceAsOfUtc > valuationAsOfUtc)
        {
            return $"{label} is dated after the valuation timestamp and cannot be used as-of {valuationAsOfUtc:O}.";
        }

        if (sourceAsOfUtc < valuationAsOfUtc.AddDays(-maximumAgeDays))
        {
            return $"{label} is stale as-of {sourceAsOfUtc:O}; maximum position age is {maximumAgeDays} day(s).";
        }

        return null;
    }

    private static string BuildSnapshotEvidenceRoute(
        DailyValuationPositionSnapshotScope scope,
        DateTimeOffset snapshotAsOfUtc)
        => $"evidence://position-snapshots/{Uri.EscapeDataString(scope.RunId)}/{Uri.EscapeDataString(scope.AccountId)}?asOf={Uri.EscapeDataString(snapshotAsOfUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture))}";

    private static PositionSnapshotOwnerScope? BuildOwnerScope(DailyValuationScheduleWorkItem workItem)
    {
        if (string.IsNullOrWhiteSpace(workItem.TenantId) ||
            string.IsNullOrWhiteSpace(workItem.CompanyId) ||
            string.IsNullOrWhiteSpace(workItem.FundProfileId) ||
            workItem.LedgerBookId == Guid.Empty ||
            string.IsNullOrWhiteSpace(workItem.EntityId))
        {
            return null;
        }

        return new PositionSnapshotOwnerScope(
            workItem.TenantId.Trim(),
            workItem.CompanyId.Trim(),
            workItem.FundProfileId.Trim(),
            workItem.LedgerBookId,
            workItem.EntityId.Trim());
    }

    private static bool IsOwnedBy(AccountSnapshotRecord snapshot, PositionSnapshotOwnerScope ownerScope)
        => string.Equals(snapshot.TenantId?.Trim(), ownerScope.TenantId, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(snapshot.CompanyId?.Trim(), ownerScope.CompanyId, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(snapshot.FundProfileId?.Trim(), ownerScope.FundProfileId, StringComparison.OrdinalIgnoreCase) &&
           snapshot.LedgerBookId == ownerScope.LedgerBookId &&
           string.Equals(snapshot.EntityId?.Trim(), ownerScope.EntityId, StringComparison.OrdinalIgnoreCase);

    private static bool SecurityContainsSymbol(SecurityDetailDto security, params string[] candidates)
    {
        var tokens = candidates
            .Where(static candidate => !string.IsNullOrWhiteSpace(candidate))
            .Select(static candidate => candidate.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return tokens.Contains(security.DisplayName) ||
               security.Identifiers.Any(identifier =>
                   tokens.Contains(identifier.Value) ||
                   (!string.IsNullOrWhiteSpace(identifier.NormalizedValue) && tokens.Contains(identifier.NormalizedValue))) ||
               security.Aliases.Any(alias => alias.IsEnabled && tokens.Contains(alias.AliasValue));
    }

    private static DailyValuationPositionResolution Blocked(string blocker)
        => new([], [], [blocker]);

    private static string RequireText(string? value, string parameterName)
        => string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("A non-empty value is required.", parameterName)
            : value.Trim();
}
