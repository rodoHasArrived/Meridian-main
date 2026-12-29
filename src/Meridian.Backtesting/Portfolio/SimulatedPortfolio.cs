using System.Collections.ObjectModel;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;
using CommissionAllocation = Meridian.FSharp.Ledger.CommissionAllocation;
using FillAllocation = Meridian.FSharp.Ledger.FillAllocation;
using LotReliefOrder = Meridian.FSharp.Ledger.LotReliefOrder;
using LotReliefOrdering = Meridian.FSharp.Ledger.LotReliefOrdering;
using TradeAccounting = Meridian.FSharp.Ledger.TradeAccounting;

namespace Meridian.Backtesting.Portfolio;

/// <summary>
/// Tracks simulated cash, margin, positions, and a typed cash-flow ledger.
/// All mutations are single-threaded (called from the engine replay loop).
/// </summary>
internal sealed partial class SimulatedPortfolio
{
    private readonly BacktestLedger? _ledger;
    private readonly IChartOfAccounts _chart;

    /// <summary>
    /// Backtest ledgers are run-local simulations, not books: per-security accounts stay keyed by
    /// ticker (the legacy <see cref="LedgerSecurityKey.Unresolved"/> key) so a simulated symbol
    /// change continues to move basis explicitly between ticker accounts. Exports into the books
    /// re-key by SecurityId through <c>BacktestLedgerExportMapper</c>.
    /// </summary>
    internal static LedgerSecurityKey SimulationKey(string symbol) => LedgerSecurityKey.Unresolved(symbol);
    private readonly IReadOnlyDictionary<string, (SecurityLotUnitKind UnitKind, decimal Multiplier)> _lotConventions;
    private readonly string _defaultBrokerageAccountId;
    private readonly Dictionary<string, AccountState> _accounts;
    private readonly Dictionary<string, decimal> _lastPrices = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<CashFlowEntry> _cashFlows = [];
    private decimal _prevEquity;
    private readonly List<LedgerIntegrityBreak> _ledgerIntegrityBreaks = [];
    // Each open position's market inputs since it opened. Every history is owned by one key and
    // appended in place, so a fill costs only its own inputs rather than the position's whole history.
    private readonly Dictionary<(string Account, string Symbol), Meridian.Contracts.Operations.MarketDataInputEvidenceHistory?> _positionInputs = new();

    public bool FailOnLedgerIntegrityBreak { get; init; }

    private Dictionary<string, double> _shortBorrowFeeRates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Annual borrow fee per symbol, charged daily (ACT/365) on short market value net of each
    /// account's short rebate. See <see cref="BacktestRequest.ShortBorrowFeeRates"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A rate is negative or not finite.</exception>
    /// <exception cref="ArgumentException">A symbol is blank or appears twice, ignoring case.</exception>
    public IReadOnlyDictionary<string, double> ShortBorrowFeeRates
    {
        get => _shortBorrowFeeRates;
        init
        {
            var rates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var (symbol, rate) in value ?? new Dictionary<string, double>())
            {
                if (string.IsNullOrWhiteSpace(symbol))
                    throw new ArgumentException("A short borrow fee was given for a blank symbol.", nameof(ShortBorrowFeeRates));
                if (!double.IsFinite(rate) || rate < 0)
                    throw new ArgumentOutOfRangeException(nameof(ShortBorrowFeeRates), rate,
                        $"The short borrow fee for {symbol.Trim()} must be a finite rate of zero or more.");
                if (!rates.TryAdd(symbol.Trim(), rate))
                    throw new ArgumentException($"A short borrow fee was given twice for {symbol.Trim()}.", nameof(ShortBorrowFeeRates));
            }

            _shortBorrowFeeRates = rates;
        }
    }
    public IReadOnlyList<LedgerIntegrityBreak> LedgerIntegrityBreaks => _ledgerIntegrityBreaks.AsReadOnly();

    /// <summary>
    /// Specific-identification closes relieved FIFO because they named no open lot, in close
    /// order. Empty unless an account selects <see cref="LotSelectionMethod.SpecificId"/>.
    /// </summary>
    public IReadOnlyList<SpecificIdLotFallback> SpecificIdLotFallbacks =>
        _accounts.Values.SelectMany(static account => account.SpecificIdFallbacks)
            .OrderBy(static fallback => fallback.ClosedAt)
            .ToArray();

    internal Func<string, DateTimeOffset, IReadOnlyList<JournalEvidenceReference>>? MarketDataEvidence { get; set; }
    internal Func<string, Guid?>? SecurityIdentity { get; set; }
    internal Func<string, DateTimeOffset, IReadOnlyList<Meridian.Contracts.Operations.MarketDataInputEvidence>>? MarketDataInputEvidence { get; set; }

    public decimal Cash => _accounts.Values.Sum(static account => account.Cash);
    public decimal MarginBalance => _accounts.Values.Sum(static account => account.MarginBalance);
    public IReadOnlyDictionary<string, decimal> LastPrices => _lastPrices;

    public SimulatedPortfolio(
        decimal initialCash,
        ICommissionModel commission,
        double annualMarginRate,
        double annualShortRebateRate,
        BacktestLedger? ledger = null,
        DateTimeOffset startTimestamp = default)
        : this(
            [FinancialAccount.CreateDefaultBrokerage(initialCash, annualMarginRate, annualShortRebateRate)],
            BacktestDefaults.DefaultBrokerageAccountId,
            commission,
            ledger,
            startTimestamp)
    {
    }

    public SimulatedPortfolio(
        IReadOnlyList<FinancialAccount> accounts,
        string defaultBrokerageAccountId,
        ICommissionModel commission,
        BacktestLedger? ledger = null,
        DateTimeOffset startTimestamp = default,
        IReadOnlyDictionary<string, (SecurityLotUnitKind UnitKind, decimal Multiplier)>? lotConventions = null)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultBrokerageAccountId);

        _ledger = ledger;
        _chart = ledger?.Policy?.Chart ?? StandardChartOfAccounts.Instance;
        _lotConventions = lotConventions is null
            ? new Dictionary<string, (SecurityLotUnitKind UnitKind, decimal Multiplier)>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, (SecurityLotUnitKind UnitKind, decimal Multiplier)>(lotConventions, StringComparer.OrdinalIgnoreCase);
        foreach (var convention in _lotConventions.Values)
        {
            if (!Meridian.Contracts.Backtesting.BacktestInstrumentSupport.CanPriceLot(convention.UnitKind, convention.Multiplier))
                throw new NotSupportedException("The simulated portfolio requires share, fund-unit, or face-value pricing with multiplier 1.");
        }
        _defaultBrokerageAccountId = defaultBrokerageAccountId.Trim();
        _accounts = accounts
            .Select(account => account.Normalize())
            .ToDictionary(account => account.AccountId, account => new AccountState(account), StringComparer.OrdinalIgnoreCase);

        if (_accounts.Count == 0)
            throw new ArgumentException("At least one financial account must be configured.", nameof(accounts));

        if (!_accounts.TryGetValue(_defaultBrokerageAccountId, out var defaultAccount))
            throw new ArgumentException($"Default brokerage account '{_defaultBrokerageAccountId}' was not configured.", nameof(defaultBrokerageAccountId));

        if (defaultAccount.Account.Kind != FinancialAccountKind.Brokerage)
            throw new ArgumentException($"Default account '{_defaultBrokerageAccountId}' must be a brokerage account.", nameof(defaultBrokerageAccountId));

        _prevEquity = _accounts.Values.Sum(static account => account.Cash);
        var openingTimestamp = startTimestamp == default ? DateTimeOffset.UtcNow : startTimestamp;

        foreach (var account in _accounts.Values)
        {
            if (account.Cash <= 0 || _ledger is null)
                continue;

            _ledger.PostLines(
                openingTimestamp,
                $"Initial capital deposit – {account.Account.DisplayName}",
                [
                    (_chart.Resolve(LedgerAccountRole.Cash, account.Account.AccountId), account.Cash, 0m),
                    (_chart.Resolve(LedgerAccountRole.Capital, account.Account.AccountId), 0m, account.Cash),
                ],
                BuildAccountMetadata(account, "capital"));
        }
    }

    // ── Quote conventions ────────────────────────────────────────────────────

    // Face-value symbols (bonds) carry quantity as face and quote prices as a clean percentage of
    // par, matching PaperTradingPortfolio. Prices stay in quote convention everywhere they are
    // stored (fills, lots, last prices, average cost) because OpenLot/ClosedLot already value
    // FaceValue lots through LotQuantity's percent-of-par conversion. Every bare quantity × price
    // money computation divides by this once: 100,000 face at 101.25 moves $101,250.
    private decimal QuoteDivisor(string symbol)
        => _lotConventions.TryGetValue(symbol, out var convention) ? QuoteDivisor(convention.UnitKind) : 1m;

    private static decimal QuoteDivisor(SecurityLotUnitKind unitKind)
        => unitKind == SecurityLotUnitKind.FaceValue ? 100m : 1m;

    private decimal Money(string symbol, decimal quantity, decimal price)
        => quantity * price / QuoteDivisor(symbol);

    // ── Price updates ────────────────────────────────────────────────────────

    public void UpdateLastPrice(string symbol, decimal price)
    {
        _lastPrices[symbol] = price;
        _priceVersion++;
        if (_cachedPositionsCore is not null)
            _changedSinceCachedPositions.Add(symbol);
    }

    // ── Order fill processing ────────────────────────────────────────────────

    public void ProcessFill(FillEvent fill)
    {
        var account = ResolveBrokerageAccount(fill.AccountId);
        var accountId = account.Account.AccountId;
        var symbol = fill.Symbol;
        var (lotUnit, lotMultiplier) = _lotConventions.TryGetValue(symbol, out var convention)
            ? convention
            : (SecurityLotUnitKind.Shares, 1m); // Legacy symbol-only replay explicitly assumes equity.
        var qty = fill.FilledQuantity;
        var price = fill.FillPrice;
        var commission = fill.Commission;

        account.Positions.TryGetValue(symbol, out var existingQty);

        var (newQty, cashImpact, projectedCash) = ProjectFill(account, fill, existingQty, account.Cash);

        var allocation = TradeAccounting.AllocateFill(existingQty, qty, commission, CommissionAllocation.Proportional);
        var positionsViewCurrent = _cachedPositionsCore is not null && _cachedPositionsVersion == _stateVersion;
        _stateVersion++;
        if (positionsViewCurrent && existingQty != 0 && newQty != 0 && _cachedPositionsCore!.ContainsKey(symbol))
        {
            // The symbol stays open in this account, so its key keeps its place in every account's
            // position map and no other symbol's state changes: the aggregate view can re-mark this
            // one symbol, as a price tick does, instead of being rebuilt. See SimulatedPortfolio.Views.
            _cachedPositionsVersion = _stateVersion;
            _changedSinceCachedPositions.Add(symbol);
        }
        account.Cash = projectedCash;
        RecordUnsettledProceeds(account, fill, cashImpact);
        account.MarginBalance = account.Cash < 0m ? account.Cash : 0m;

        account.Positions[symbol] = newQty;

        decimal costBasisRemoved = 0m;
        decimal shortOriginalProceeds = 0m;
        var shortOpenQty = (long)allocation.OpenShort;

        if (allocation.OpenLong > 0m)
        {
            if (!account.Lots.TryGetValue(symbol, out var lots))
            {
                lots = new LinkedList<OpenLot>();
                account.Lots[symbol] = lots;
            }

            lots.AddLast(new OpenLot(Guid.NewGuid(), symbol, (long)allocation.OpenLong, price, fill.FilledAt, fill.FillId, account.Account.AccountId)
            {
                UnitKind = lotUnit,
                Multiplier = lotMultiplier,
                FunctionalCurrency = _ledger?.Policy?.FunctionalCurrency,
                SecurityId = SecurityIdentity?.Invoke(symbol),
                EntryCommission = allocation.OpeningCommission
            });
        }
        else if (allocation.CloseLong > 0m)
        {
            var closeQty = (long)allocation.CloseLong;
            var realised = RealiseLots(account, symbol, closeQty, price, fill.FilledAt, fill.FillId, fill.TargetLotId,
                allocation.ClosingCommission);
            account.RealizedPnl[symbol] = account.RealizedPnl.GetValueOrDefault(symbol) + realised;
            costBasisRemoved = Money(symbol, closeQty, price) - realised;
        }

        if (shortOpenQty > 0)
        {
            if (!account.ShortLots.TryGetValue(symbol, out var shortLots))
            {
                shortLots = new LinkedList<OpenLot>();
                account.ShortLots[symbol] = shortLots;
            }

            shortLots.AddLast(new OpenLot(
                Guid.NewGuid(),
                symbol,
                shortOpenQty,
                price,
                fill.FilledAt,
                fill.FillId,
                account.Account.AccountId)
            {
                UnitKind = lotUnit,
                Multiplier = lotMultiplier,
                FunctionalCurrency = _ledger?.Policy?.FunctionalCurrency,
                SecurityId = SecurityIdentity?.Invoke(symbol),
                IsShort = true,
                EntryCommission = allocation.OpeningCommission
            });
        }

        if (allocation.CoverShort > 0m)
        {
            decimal shortRealised;
            (shortRealised, shortOriginalProceeds) = RealiseShortLots(account, symbol, (long)allocation.CoverShort,
                price, fill.FilledAt, fill.FillId, fill.TargetLotId, allocation.ClosingCommission);
            account.RealizedPnl[symbol] = account.RealizedPnl.GetValueOrDefault(symbol) + shortRealised;
        }

        if (newQty == 0)
        {
            account.Positions.Remove(symbol);
            account.AvgCost.Remove(symbol);
        }
        else
        {
            account.AvgCost[symbol] = ComputeAvgCost(account, symbol);
        }

        _cashFlows.Add(new TradeCashFlow(fill.FilledAt, -Money(symbol, qty, price), symbol, qty, price, accountId));

        if (commission > 0)
            _cashFlows.Add(new CommissionCashFlow(fill.FilledAt, -commission, symbol, fill.OrderId, accountId));

        // Post double-entry journal entries to ledger
        PostFillLedgerEntries(account, fill, allocation, existingQty, newQty, costBasisRemoved, shortOriginalProceeds);
        CleanupSymbolIfFlat(account, symbol);
    }

    public void ApplyAssetEvent(AssetEvent assetEvent)
    {
        ArgumentNullException.ThrowIfNull(assetEvent);

        if (assetEvent.EventType == AssetEventType.ReturnOfCapital && assetEvent.HasPositionTransformation)
            throw new InvalidOperationException("Return of capital must be applied separately from a position transformation.");
        if (assetEvent.EventType == AssetEventType.ReturnOfCapital && assetEvent.CashPerShare < 0m)
            throw new InvalidOperationException("A return-of-capital reversal requires the original basis and excess-gain allocation; negative distributions cannot infer those facts.");

        var symbol = assetEvent.Symbol;
        var targetSymbol = assetEvent.DestinationSymbol;
        if (assetEvent.HasPositionTransformation && assetEvent.PositionFactor <= 0m)
            throw new InvalidOperationException($"Asset event factor must be positive for {symbol}.");

        var (authoritativeReferencePrice, referencePriceSymbol) = assetEvent.HasPositionTransformation
            ? ResolveMarketReferencePrice(assetEvent)
            : (null, null);
        // Freeze every impacted account and its cash-in-lieu reference before mutating any
        // position or global mark. This prevents account iteration order from changing a later
        // account's economics; an account-specific average-cost fallback remains account-specific.
        var impactedAccounts = _accounts.Values
            .Where(static account => account.Account.Kind == FinancialAccountKind.Brokerage)
            .Select(account => (
                Account: account,
                ExistingQuantity: account.Positions.GetValueOrDefault(symbol)))
            .Where(static item => item.ExistingQuantity != 0)
            .Select(item => (
                item.Account,
                item.ExistingQuantity,
                ReferencePrice: assetEvent.HasPositionTransformation
                    ? authoritativeReferencePrice ?? ResolveReferencePrice(
                        item.Account,
                        assetEvent,
                        item.ExistingQuantity,
                        assetEvent.PositionFactor)
                    : (decimal?)null))
            .ToArray();

        if (_canonicalActions is not null && impactedAccounts.Any(item =>
            item.Account.Cash + item.ExistingQuantity * assetEvent.CashPerShare < 0m))
            throw new NotSupportedException("Canonical raw-price replay requires fully funded asset-event fees.");

        // Combining unlike directions requires explicit close/cover economics. A corporate action
        // cannot silently net a transformed source book against an existing opposite-direction
        // destination book because doing so would leave the aggregate quantity, lot direction,
        // and retained basis in disagreement. Validate the entire account set before any mutation.
        if (assetEvent.HasPositionTransformation &&
            !targetSymbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var impacted in impactedAccounts)
            {
                var transformedQuantity = ConvertToWholeUnits(
                    impacted.ExistingQuantity * assetEvent.PositionFactor);
                var existingTargetQuantity = impacted.Account.Positions.GetValueOrDefault(targetSymbol);
                if (transformedQuantity != 0 &&
                    existingTargetQuantity != 0 &&
                    (transformedQuantity > 0) != (existingTargetQuantity > 0))
                {
                    throw new InvalidOperationException(
                        $"Asset event {symbol} -> {targetSymbol} would combine opposite position directions " +
                        $"in account '{impacted.Account.Account.AccountId}'. Close or cover the destination " +
                        "position before applying the event.");
                }
            }
        }

        _stateVersion++;

        foreach (var impacted in impactedAccounts)
        {
            var account = impacted.Account;
            var existingQty = impacted.ExistingQuantity;
            if (assetEvent.HasPositionTransformation && !targetSymbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
            {
                var from = (account.Account.AccountId.ToUpperInvariant(), symbol.ToUpperInvariant());
                var to = (account.Account.AccountId.ToUpperInvariant(), targetSymbol.ToUpperInvariant());
                if (_positionInputs.Remove(from, out var prior))
                    _positionInputs[to] = !_positionInputs.TryGetValue(to, out var target) ? prior
                        : prior is null || target is null ? null : MergeInputs(prior, target);
            }

            decimal totalCashImpact = 0m;
            decimal basisReturned = 0m;
            PositionTransformationResult transformation = default;
            if (assetEvent.HasPositionTransformation)
            {
                transformation = ApplyPositionTransformation(
                    account,
                    assetEvent,
                    existingQty,
                    targetSymbol,
                    impacted.ReferencePrice,
                    referencePriceSymbol);
                totalCashImpact += transformation.CashInLieu;
            }

            if (assetEvent.CashPerShare != 0m)
                totalCashImpact += ApplyPerShareCashAdjustment(account, assetEvent, existingQty, out basisReturned);

            account.MarginBalance = account.Cash < 0m ? account.Cash : 0m;
            _cashFlows.Add(new AssetEventCashFlow(
                assetEvent.EffectiveAt,
                totalCashImpact,
                symbol,
                assetEvent.EventType,
                existingQty,
                assetEvent.CashPerShare,
                assetEvent.TargetSymbol,
                assetEvent.PositionFactor,
                assetEvent.Description)
            {
                AccountId = account.Account.AccountId,
                PositionEvidenceVersion = 1,
                QuantityUnit = _lotConventions.TryGetValue(symbol, out var effectUnit) ? effectUnit.UnitKind : SecurityLotUnitKind.Shares,
                LotMultiplier = _lotConventions.TryGetValue(symbol, out var effectMultiplier) ? effectMultiplier.Multiplier : 1m,
                FunctionalCurrency = _ledger?.Policy?.FunctionalCurrency,
                BasisReturned = basisReturned,
                FractionalUnits = transformation.FractionalUnits,
                BasisDisposed = transformation.BasisDisposed,
                RealizedPnl = transformation.RealizedPnl,
                EntryCommissionDisposed = transformation.EntryCommissionDisposed
            });
        }

        var hasSuccessorPosition = impactedAccounts.Any(item =>
            ConvertToWholeUnits(item.ExistingQuantity * assetEvent.PositionFactor) != 0);
        if (authoritativeReferencePrice is > 0m && hasSuccessorPosition)
        {
            _lastPrices[targetSymbol] = authoritativeReferencePrice.Value;
        }

        if (assetEvent.HasPositionTransformation &&
            targetSymbol.Equals(symbol, StringComparison.OrdinalIgnoreCase) &&
            !hasSuccessorPosition)
        {
            _lastPrices.Remove(symbol);
        }

        if (assetEvent.HasPositionTransformation &&
            !targetSymbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
        {
            _lastPrices.Remove(symbol);
        }
    }

    // ── Day-end accruals ─────────────────────────────────────────────────────

    // ACT/365 fixed: the engine accrues on every calendar date, including weekends.
    public void AccrueDailyInterest(DateOnly date)
    {
        _stateVersion++;
        var ts = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        foreach (var account in _accounts.Values)
        {
            if (account.MarginBalance < 0 && account.Rules.AnnualMarginRate != 0)
            {
                var interest = account.MarginBalance * (decimal)(account.Rules.AnnualMarginRate / 365.0);
                account.Cash += interest;
                account.MarginBalance = account.Cash < 0m ? account.Cash : 0m;
                _cashFlows.Add(new MarginInterestCashFlow(ts, interest, account.MarginBalance, account.Rules.AnnualMarginRate, account.Account.AccountId));

                var charge = Math.Abs(interest);
                _ledger?.PostLines(
                    ts,
                    $"Margin interest accrual – {account.Account.DisplayName} ({account.Rules.AnnualMarginRate:P2} p.a.)",
                    [
                        (_chart.Resolve(LedgerAccountRole.MarginInterestExpense, account.Account.AccountId), interest < 0 ? charge : 0m, interest > 0 ? charge : 0m),
                        (_chart.Resolve(LedgerAccountRole.Cash, account.Account.AccountId), interest > 0 ? charge : 0m, interest < 0 ? charge : 0m),
                    ],
                    BuildAccountMetadata(account, "margin_interest"));
            }

            if (account.Rules.AnnualCashInterestRate > 0 && account.Cash > 0)
            {
                var cashInterest = account.Cash * (decimal)(account.Rules.AnnualCashInterestRate / 365.0);
                account.Cash += cashInterest;
                _cashFlows.Add(new CashInterestCashFlow(ts, cashInterest, account.Rules.AnnualCashInterestRate, account.Account.AccountId));
                _ledger?.PostLines(
                    ts,
                    $"Cash interest accrual – {account.Account.DisplayName} ({account.Rules.AnnualCashInterestRate:P2} p.a.)",
                    [
                        (_chart.Resolve(LedgerAccountRole.Cash, account.Account.AccountId), cashInterest, 0m),
                        (_chart.Resolve(LedgerAccountRole.CashInterestIncome, account.Account.AccountId), 0m, cashInterest),
                    ],
                    BuildAccountMetadata(account, "cash_interest"));
            }

            foreach (var (symbol, qty) in account.Positions)
            {
                if (qty >= 0)
                    continue;

                // Net short financing: the account's rebate less the symbol's borrow fee. A
                // negative net rate is a charge, posted through the same rebate account.
                var netRate = account.Rules.AnnualShortRebateRate - _shortBorrowFeeRates.GetValueOrDefault(symbol, 0d);
                if (netRate == 0)
                    continue;

                var lastPrice = _lastPrices.GetValueOrDefault(symbol, 0m);
                if (lastPrice <= 0)
                    continue;

                var shortNotional = Money(symbol, Math.Abs(qty), lastPrice);
                var rebate = shortNotional * (decimal)(netRate / 365.0);
                account.Cash += rebate;
                _cashFlows.Add(new ShortRebateCashFlow(ts, rebate, symbol, Math.Abs(qty), netRate, account.Account.AccountId));

                _ledger?.PostLines(
                    ts,
                    netRate > 0
                        ? $"Short rebate – {symbol} / {account.Account.DisplayName} ({netRate:P2} p.a.)"
                        : $"Short borrow fee – {symbol} / {account.Account.DisplayName} ({-netRate:P2} p.a. net)",
                    [
                        (_chart.Resolve(LedgerAccountRole.Cash, account.Account.AccountId), Math.Max(rebate, 0m), Math.Max(-rebate, 0m)),
                        (_chart.Resolve(LedgerAccountRole.ShortRebateIncome, account.Account.AccountId), Math.Max(-rebate, 0m), Math.Max(rebate, 0m)),
                    ],
                    BuildAccountMetadata(account, "short_rebate", symbol) with
                    {
                        EvidenceReferences = MarketDataEvidence?.Invoke(symbol,
                            new DateTimeOffset(date.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero)) ?? []
                    });
            }

            // Rebates and borrow fees move cash after the margin-interest gate above, so the
            // cached balance must follow them or the next day's interest uses a stale figure.
            account.MarginBalance = account.Cash < 0m ? account.Cash : 0m;
        }
    }

    // ── Snapshot ─────────────────────────────────────────────────────────────

    public PortfolioSnapshot TakeSnapshot(DateTimeOffset timestamp, DateOnly date)
    {
        var positions = BuildAggregatePositions();
        var accountSnapshots = BuildAccountSnapshots();
        var longMv = accountSnapshots.Values.Sum(snapshot => snapshot.LongMarketValue);
        var shortMv = accountSnapshots.Values.Sum(snapshot => snapshot.ShortMarketValue);
        var equity = accountSnapshots.Values.Sum(snapshot => snapshot.Equity);
        var dailyReturn = _prevEquity == 0 ? 0m : (equity - _prevEquity) / _prevEquity;
        _prevEquity = equity;

        var dayCashFlows = _cashFlows.ToList();
        _cashFlows.Clear();

        var snapshot = new PortfolioSnapshot(timestamp, date, Cash, MarginBalance, longMv, shortMv, equity, dailyReturn, positions, accountSnapshots, dayCashFlows)
        {
            FunctionalCurrency = _ledger?.Policy?.FunctionalCurrency,
            DividendReceivable = accountSnapshots.Values.Sum(static account => account.DividendReceivable)
        };
        if (_ledger is not null)
        {
            var breaks = BacktestLedgerIntegrityValidator.Validate(_ledger, snapshot);
            _ledgerIntegrityBreaks.AddRange(breaks);
            if (FailOnLedgerIntegrityBreak && breaks.Count > 0)
                throw new LedgerIntegrityException(breaks);
        }
        return snapshot;
    }

    /// <summary>
    /// Returns total equity across all accounts. Computed from account state with the same
    /// per-account formula and the same summation order as the account snapshots, so it equals
    /// <c>GetAccountSnapshots().Values.Sum(s =&gt; s.Equity)</c> exactly, without copying every
    /// position, open lot and closed lot on each call.
    /// </summary>
    public decimal ComputeCurrentEquity()
    {
        if (_cachedEquityVersion == _stateVersion && _cachedEquityPriceVersion == _priceVersion)
            return _cachedEquity;

        var equity = 0m;
        foreach (var account in _accounts.Values)
            equity += ComputeAccountValuation(account).Equity;

        _cachedEquity = equity;
        _cachedEquityVersion = _stateVersion;
        _cachedEquityPriceVersion = _priceVersion;
        return equity;
    }

    public IReadOnlyDictionary<string, Position> GetCurrentPositions() => BuildAggregatePositions();

    public IReadOnlyDictionary<string, FinancialAccountSnapshot> GetAccountSnapshots() => BuildAccountSnapshots();

    /// <summary>Returns all open lots across all accounts, optionally filtered by symbol.</summary>
    public IReadOnlyList<OpenLot> GetOpenLots(string? symbol = null)
    {
        var result = new List<OpenLot>();
        foreach (var account in _accounts.Values)
        {
            foreach (var (sym, lots) in account.Lots)
            {
                if (symbol != null && !sym.Equals(symbol, StringComparison.OrdinalIgnoreCase))
                    continue;
                result.AddRange(lots);
            }

            foreach (var (sym, lots) in account.ShortLots)
            {
                if (symbol != null && !sym.Equals(symbol, StringComparison.OrdinalIgnoreCase))
                    continue;
                result.AddRange(lots);
            }
        }
        return result;
    }

    /// <summary>Returns all closed lots across all accounts, optionally filtered by symbol.</summary>
    public IReadOnlyList<ClosedLot> GetClosedLots(string? symbol = null)
    {
        var result = new List<ClosedLot>();
        foreach (var account in _accounts.Values)
        {
            foreach (var lot in account.ClosedLots)
            {
                if (symbol != null && !lot.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
                    continue;
                result.Add(lot);
            }
        }
        return result;
    }

    // ── Private helpers ──────────────────────────────────────────────────────

    private decimal ApplyPerShareCashAdjustment(AccountState account, AssetEvent assetEvent, long quantity, out decimal basisReturned)
    {
        basisReturned = 0m;
        if (assetEvent.EventType == AssetEventType.ReturnOfCapital && quantity > 0)
            return ApplyReturnOfCapital(account, assetEvent, quantity, out basisReturned);

        var amount = quantity * assetEvent.CashPerShare;
        account.Cash += amount;
        PostAssetCashLedgerEntry(account, assetEvent, amount, quantity, assetEvent.Symbol, assetEvent.TargetSymbol);
        return amount;
    }

    private decimal ApplyReturnOfCapital(AccountState account, AssetEvent assetEvent, long quantity, out decimal basisRelieved)
    {
        var amount = quantity * assetEvent.CashPerShare;
        basisRelieved = 0m;
        if (account.Lots.TryGetValue(assetEvent.Symbol, out var lots))
        {
            for (var node = lots.First; node is not null; node = node.Next)
            {
                var lot = node.Value;
                var components = lot.BasisComponents.Count > 0
                    ? lot.BasisComponents
                    : new[] { new OpenLotBasisComponent(lot.LotId, lot.OpenFillId, lot.OpenedAt, lot.Quantity, lot.CostBasis())
                        { EntryCommission = lot.EntryCommission } };
                var adjusted = components.Select(component => component with
                {
                    AllocatedBasis = Math.Max(0m, component.AllocatedBasis - component.SuccessorQuantity * assetEvent.CashPerShare)
                }).ToArray();
                var remainingBasis = adjusted.Sum(static component => component.AllocatedBasis);
                basisRelieved += lot.CostBasis() - remainingBasis;
                node.Value = lot with { EntryPrice = remainingBasis / lot.Quantity * QuoteDivisor(lot.UnitKind), BasisComponents = adjusted };
            }
        }

        account.Cash += amount;
        account.AvgCost[assetEvent.Symbol] = ComputeAvgCost(account, assetEvent.Symbol);
        var gain = amount - basisRelieved;
        account.RealizedPnl[assetEvent.Symbol] = account.RealizedPnl.GetValueOrDefault(assetEvent.Symbol) + gain;
        if (_ledger is not null && amount != 0m)
        {
            var accountId = account.Account.AccountId;
            var lines = new List<(LedgerAccount account, decimal debit, decimal credit)>();
            var cashAccount = _chart.Resolve(LedgerAccountRole.Cash, accountId);
            var securitiesAccount = _chart.Resolve(LedgerAccountRole.Securities, accountId, SimulationKey(assetEvent.Symbol));
            if (amount > 0m)
                lines.Add((cashAccount, amount, 0m));
            else
                lines.Add((cashAccount, 0m, -amount));
            if (basisRelieved > 0m)
                lines.Add((securitiesAccount, 0m, basisRelieved));
            else if (basisRelieved < 0m)
                lines.Add((securitiesAccount, -basisRelieved, 0m));
            if (gain > 0m)
                lines.Add((_chart.Resolve(LedgerAccountRole.RealizedGain, accountId), 0m, gain));
            PostInvestingLedgerLines(assetEvent.EffectiveAt, string.IsNullOrWhiteSpace(assetEvent.Description)
                    ? $"Return of capital – {assetEvent.Symbol}" : assetEvent.Description,
                lines, BuildAssetEventMetadata(account, assetEvent, assetEvent.Symbol, null, quantity, amount, null));
        }
        return amount;
    }

    private PositionTransformationResult ApplyPositionTransformation(
        AccountState account,
        AssetEvent assetEvent,
        long existingQty,
        string targetSymbol,
        decimal? referencePriceOverride,
        string? referencePriceSymbol)
    {
        var factor = assetEvent.PositionFactor;
        if (factor <= 0m)
            throw new InvalidOperationException($"Asset event factor must be positive for {assetEvent.Symbol}.");

        var transformedQtyDecimal = existingQty * factor;
        var transformedQty = ConvertToWholeUnits(transformedQtyDecimal);
        var fractionalUnits = transformedQtyDecimal - transformedQty;
        var referencePrice = referencePriceOverride ?? ResolveReferencePrice(account, assetEvent, existingQty, factor);
        var cashInLieu = fractionalUnits * referencePrice;

        var sourceLongBasis = ComputeLotBasis(account.Lots.GetValueOrDefault(assetEvent.Symbol));
        var sourceShortBasis = ComputeLotBasis(account.ShortLots.GetValueOrDefault(assetEvent.Symbol));
        var transformedLotQuantity = Math.Abs(transformedQty);
        var transformedLongLots = TransformLots(
            account.Lots.GetValueOrDefault(assetEvent.Symbol),
            factor,
            transformedLotQuantity,
            targetSymbol);
        var transformedShortLots = TransformLots(
            account.ShortLots.GetValueOrDefault(assetEvent.Symbol),
            factor,
            transformedLotQuantity,
            targetSymbol);
        if (!targetSymbol.Equals(assetEvent.Symbol, StringComparison.OrdinalIgnoreCase))
        {
            transformedLongLots = new LinkedList<OpenLot>(transformedLongLots.Select(lot => lot with { SecurityId = SecurityIdentity?.Invoke(targetSymbol) }));
            transformedShortLots = new LinkedList<OpenLot>(transformedShortLots.Select(lot => lot with { SecurityId = SecurityIdentity?.Invoke(targetSymbol) }));
        }
        var sourceBasis = existingQty < 0 ? sourceShortBasis : sourceLongBasis;
        var retainedBasis = existingQty < 0
            ? ComputeLotBasis(transformedShortLots)
            : ComputeLotBasis(transformedLongLots);
        var fractionalBasis = Math.Max(0m, sourceBasis - retainedBasis);
        var sourceEntryCommission = (existingQty < 0
            ? account.ShortLots.GetValueOrDefault(assetEvent.Symbol)
            : account.Lots.GetValueOrDefault(assetEvent.Symbol))?.Sum(static lot => lot.EntryCommission) ?? 0m;
        var retainedEntryCommission = (existingQty < 0 ? transformedShortLots : transformedLongLots)
            .Sum(static lot => lot.EntryCommission);
        var disposedEntryCommission = sourceEntryCommission - retainedEntryCommission;
        var fractionalRealized = fractionalUnits == 0m
            ? 0m
            : existingQty < 0
                ? fractionalBasis + cashInLieu
                : cashInLieu - fractionalBasis;
        var transformedRealized = account.RealizedPnl.GetValueOrDefault(assetEvent.Symbol);
        var existingTargetRealized = targetSymbol.Equals(assetEvent.Symbol, StringComparison.OrdinalIgnoreCase)
            ? 0m
            : account.RealizedPnl.GetValueOrDefault(targetSymbol);
        var successorRealized = existingTargetRealized + transformedRealized + fractionalRealized;

        RemoveSymbolState(account, assetEvent.Symbol);

        if (transformedQty != 0)
        {
            account.Positions[targetSymbol] = account.Positions.GetValueOrDefault(targetSymbol) + transformedQty;
            MergeLots(account.Lots, targetSymbol, transformedLongLots);
            MergeLots(account.ShortLots, targetSymbol, transformedShortLots);
            account.AvgCost[targetSymbol] = ComputeAvgCost(account, targetSymbol);
        }

        if (successorRealized != 0m || transformedQty != 0)
            account.RealizedPnl[targetSymbol] = successorRealized;

        if (cashInLieu != 0m)
            account.Cash += cashInLieu;

        PostAssetPositionTransformationLedgerEntries(
            account,
            assetEvent,
            existingQty,
            targetSymbol,
            retainedBasis,
            fractionalBasis,
            cashInLieu,
            fractionalRealized,
            referencePriceSymbol);

        return new PositionTransformationResult(
            cashInLieu,
            fractionalUnits,
            fractionalBasis,
            fractionalRealized,
            disposedEntryCommission);
    }

    private decimal ResolveReferencePrice(AccountState account, AssetEvent assetEvent, long existingQty, decimal factor)
    {
        if (assetEvent.ReferencePrice is { } explicitReference && explicitReference > 0m)
            return explicitReference;

        if (!assetEvent.DestinationSymbol.Equals(assetEvent.Symbol, StringComparison.OrdinalIgnoreCase) &&
            _lastPrices.TryGetValue(assetEvent.DestinationSymbol, out var destinationPrice) &&
            destinationPrice > 0m)
            return destinationPrice;

        if (_lastPrices.TryGetValue(assetEvent.Symbol, out var sourcePrice) && sourcePrice > 0m)
            return factor == 0m ? sourcePrice : sourcePrice / Math.Abs(factor);

        var avgCost = account.AvgCost.GetValueOrDefault(assetEvent.Symbol, 0m);
        if (avgCost > 0m)
            return factor == 0m ? avgCost : avgCost / Math.Abs(factor);

        return existingQty == 0 ? 0m : 1m;
    }

    private (decimal? Price, string? Symbol) ResolveMarketReferencePrice(AssetEvent assetEvent)
    {
        if (assetEvent.ReferencePrice is > 0m)
            return (assetEvent.ReferencePrice, null);

        if (!assetEvent.DestinationSymbol.Equals(assetEvent.Symbol, StringComparison.OrdinalIgnoreCase) &&
            _lastPrices.TryGetValue(assetEvent.DestinationSymbol, out var destinationPrice) &&
            destinationPrice > 0m)
        {
            return (destinationPrice, assetEvent.DestinationSymbol);
        }

        if (_lastPrices.TryGetValue(assetEvent.Symbol, out var sourcePrice) && sourcePrice > 0m)
        {
            var price = assetEvent.PositionFactor == 0m
                ? sourcePrice
                : sourcePrice / Math.Abs(assetEvent.PositionFactor);
            return (price, assetEvent.Symbol);
        }

        return (null, null);
    }

    private void PostAssetCashLedgerEntry(
        AccountState account,
        AssetEvent assetEvent,
        decimal amount,
        long quantity,
        string symbol,
        string? relatedSymbol,
        string? suffix = null)
    {
        if (_ledger is null || amount == 0m)
            return;

        var accountId = account.Account.AccountId;
        var counterpartyAccount = SelectAssetEventAccount(assetEvent.EventType, amount, accountId);
        var cashAccount = _chart.Resolve(LedgerAccountRole.Cash, accountId);
        var metadata = BuildAssetEventMetadata(account, assetEvent, symbol, relatedSymbol, quantity, amount, suffix);
        var description = string.IsNullOrWhiteSpace(assetEvent.Description)
            ? $"{assetEvent.EventType} – {symbol}" + (string.IsNullOrWhiteSpace(relatedSymbol) || relatedSymbol.Equals(symbol, StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : $" -> {relatedSymbol}") + (string.IsNullOrWhiteSpace(suffix) ? string.Empty : $" ({suffix})")
            : assetEvent.Description + (string.IsNullOrWhiteSpace(suffix) ? string.Empty : $" ({suffix})");

        if (amount > 0)
        {
            _ledger.PostLines(
                assetEvent.EffectiveAt,
                description,
                [
                    (cashAccount, amount, 0m),
                    (counterpartyAccount, 0m, amount),
                ],
                metadata);
        }
        else
        {
            var outflow = Math.Abs(amount);
            _ledger.PostLines(
                assetEvent.EffectiveAt,
                description,
                [
                    (counterpartyAccount, outflow, 0m),
                    (cashAccount, 0m, outflow),
                ],
                metadata);
        }
    }

    private LedgerAccount SelectAssetEventAccount(AssetEventType eventType, decimal amount, string accountId) => eventType switch
    {
        AssetEventType.Dividend => amount >= 0m ? _chart.Resolve(LedgerAccountRole.DividendIncome, accountId) : _chart.Resolve(LedgerAccountRole.DividendExpense, accountId),
        AssetEventType.Coupon => amount >= 0m ? _chart.Resolve(LedgerAccountRole.CouponIncome, accountId) : _chart.Resolve(LedgerAccountRole.CouponExpense, accountId),
        AssetEventType.Fee => _chart.Resolve(LedgerAccountRole.CorporateActionExpense, accountId),
        _ => amount >= 0m ? _chart.Resolve(LedgerAccountRole.CorporateActionIncome, accountId) : _chart.Resolve(LedgerAccountRole.CorporateActionExpense, accountId),
    };

    private JournalEntryMetadata BuildAssetEventMetadata(
        AccountState account,
        AssetEvent assetEvent,
        string symbol,
        string? relatedSymbol,
        long quantity,
        decimal amount,
        string? suffix)
    {
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["event_type"] = assetEvent.EventType.ToString(),
            ["cash_per_share"] = assetEvent.CashPerShare.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["position_factor"] = assetEvent.PositionFactor.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["units_impacted"] = quantity.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["cash_impact"] = amount.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

        if (!string.IsNullOrWhiteSpace(relatedSymbol))
            tags["related_symbol"] = relatedSymbol!;

        if (!string.IsNullOrWhiteSpace(suffix))
            tags["ticket_variant"] = suffix!;

        return BuildAccountMetadata(account, $"asset_event_{assetEvent.EventType.ToString().ToLowerInvariant()}", symbol) with
        {
            Tags = tags,
            EvidenceReferences = assetEvent.EvidenceReferences ?? []
        };
    }

    private static long ConvertToWholeUnits(decimal quantity) => quantity >= 0m
        ? (long)Math.Floor(quantity)
        : (long)Math.Ceiling(quantity);

    private static LinkedList<OpenLot> TransformLots(
        LinkedList<OpenLot>? source,
        decimal factor,
        long transformedPositionQuantity,
        string targetSymbol)
    {
        var result = new LinkedList<OpenLot>();
        if (source is null || source.Count == 0 || transformedPositionQuantity <= 0)
            return result;

        var absoluteFactor = Math.Abs(factor);
        var exactTransformedQuantity = source.Sum(static lot => lot.Quantity) * absoluteFactor;
        if (exactTransformedQuantity <= 0m)
            return result;

        if (ConvertToWholeUnits(exactTransformedQuantity) != transformedPositionQuantity)
        {
            throw new InvalidOperationException(
                "Corporate-action lot quantity does not reconcile to the transformed position quantity.");
        }

        // Allocate exact successor entitlements in FIFO order. Existing component provenance is
        // flattened and scaled, so a second corporate action does not turn a prior composite into
        // one opaque source lot. A fractional entitlement carries its own basis into the next
        // component instead of assigning all earlier basis to whichever lot crosses a cumulative
        // whole-unit boundary. For example, lots of 3 @ $100 and 1 @ $200 in a 1-for-2 reverse
        // split become 1 @ $200 plus a synthesized 1 @ $300 lot assembled from the two remaining
        // half-share entitlements.
        var remainingWholeUnits = transformedPositionQuantity;
        var pendingQuantity = 0m;
        var pendingBasis = 0m;
        OpenLot? pendingTemplate = null;
        var pendingComponents = new List<OpenLotBasisComponent>();
        var pendingParentLotIds = new List<Guid>();
        var outputOrdinal = 0;

        foreach (var lot in source)
        {
            IReadOnlyList<OpenLotBasisComponent> sourceComponents = lot.BasisComponents is { Count: > 0 }
                ? lot.BasisComponents
                :
                [
                    new OpenLotBasisComponent(
                        lot.LotId,
                        lot.OpenFillId,
                        lot.OpenedAt,
                        lot.Quantity,
                        lot.CostBasis()) { EntryCommission = lot.EntryCommission }
                ];

            if (sourceComponents.Sum(static component => component.SuccessorQuantity) != lot.Quantity)
            {
                throw new InvalidOperationException(
                    $"Corporate-action lot '{lot.LotId:N}' component quantities do not reconcile to its whole quantity.");
            }

            foreach (var sourceComponent in sourceComponents)
            {
                var unallocatedEntitlement = sourceComponent.SuccessorQuantity * absoluteFactor;
                var unallocatedBasis = sourceComponent.AllocatedBasis;
                var unallocatedCommission = sourceComponent.EntryCommission;

                if (pendingQuantity > 0m && remainingWholeUnits > 0)
                {
                    var consumed = Math.Min(1m - pendingQuantity, unallocatedEntitlement);
                    if (consumed > 0m)
                    {
                        var consumedCommission = AllocateCommission(ref unallocatedCommission, consumed, unallocatedEntitlement);
                        var consumedBasis = TakeAllocatedBasis(
                            ref unallocatedEntitlement,
                            ref unallocatedBasis,
                            consumed);
                        pendingQuantity += consumed;
                        pendingBasis += consumedBasis;
                        AddBasisComponent(
                            pendingComponents,
                            sourceComponent,
                            consumed,
                            consumedBasis,
                            consumedCommission);
                        AddParentLot(pendingParentLotIds, lot.LotId);
                    }

                    if (pendingQuantity == 1m)
                    {
                        result.AddLast(CreateTransformedLot(
                            pendingTemplate!,
                            targetSymbol,
                            1,
                            pendingBasis,
                            pendingComponents,
                            absoluteFactor,
                            outputOrdinal,
                            pendingParentLotIds,
                            synthesizeIdentity: true));
                        outputOrdinal++;
                        remainingWholeUnits--;
                        pendingQuantity = 0m;
                        pendingBasis = 0m;
                        pendingTemplate = null;
                        pendingComponents.Clear();
                        pendingParentLotIds.Clear();
                    }
                }

                if (remainingWholeUnits > 0)
                {
                    var wholeFromComponent = Math.Min(
                        remainingWholeUnits,
                        ConvertToWholeUnits(unallocatedEntitlement));
                    if (wholeFromComponent > 0)
                    {
                        var directCommission = AllocateCommission(ref unallocatedCommission, wholeFromComponent, unallocatedEntitlement);
                        var directBasis = TakeAllocatedBasis(
                            ref unallocatedEntitlement,
                            ref unallocatedBasis,
                            wholeFromComponent);
                        var directComponent = sourceComponent with
                        {
                            SuccessorQuantity = wholeFromComponent,
                            AllocatedBasis = directBasis,
                            EntryCommission = directCommission
                        };
                        result.AddLast(CreateTransformedLot(
                            lot,
                            targetSymbol,
                            wholeFromComponent,
                            directBasis,
                            [directComponent],
                            absoluteFactor,
                            outputOrdinal,
                            [lot.LotId],
                            synthesizeIdentity: lot.BasisComponents.Count > 1));
                        outputOrdinal++;
                        remainingWholeUnits -= wholeFromComponent;
                    }
                }

                if (unallocatedEntitlement > 0m)
                {
                    pendingTemplate ??= lot;
                    pendingQuantity += unallocatedEntitlement;
                    pendingBasis += unallocatedBasis;
                    AddBasisComponent(
                        pendingComponents,
                        sourceComponent,
                        unallocatedEntitlement,
                        unallocatedBasis,
                        unallocatedCommission);
                    AddParentLot(pendingParentLotIds, lot.LotId);
                }
            }
        }

        if (remainingWholeUnits != 0 || result.Last is null || pendingQuantity >= 1m)
            throw new InvalidOperationException("Corporate-action lot allocation did not match the transformed position quantity.");

        return result;
    }

    private static decimal TakeAllocatedBasis(
        ref decimal remainingQuantity,
        ref decimal remainingBasis,
        decimal quantity)
    {
        if (quantity <= 0m || quantity > remainingQuantity)
            throw new ArgumentOutOfRangeException(nameof(quantity));

        var allocatedBasis = quantity == remainingQuantity
            ? remainingBasis
            : remainingBasis * quantity / remainingQuantity;
        remainingQuantity -= quantity;
        remainingBasis -= allocatedBasis;
        return allocatedBasis;
    }

    private static void AddBasisComponent(
        List<OpenLotBasisComponent> components,
        OpenLotBasisComponent source,
        decimal successorQuantity,
        decimal allocatedBasis,
        decimal entryCommission)
    {
        if (components.Count > 0 &&
            components[^1].SourceLotId == source.SourceLotId &&
            components[^1].SourceOpenFillId == source.SourceOpenFillId &&
            components[^1].OpenedAt == source.OpenedAt)
        {
            var previous = components[^1];
            components[^1] = previous with
            {
                SuccessorQuantity = previous.SuccessorQuantity + successorQuantity,
                AllocatedBasis = previous.AllocatedBasis + allocatedBasis,
                EntryCommission = previous.EntryCommission + entryCommission
            };
            return;
        }

        components.Add(source with
        {
            SuccessorQuantity = successorQuantity,
            AllocatedBasis = allocatedBasis,
            EntryCommission = entryCommission
        });
    }

    private static void AddParentLot(List<Guid> parentLotIds, Guid lotId)
    {
        if (parentLotIds.Count == 0 || parentLotIds[^1] != lotId)
            parentLotIds.Add(lotId);
    }

    private static OpenLot CreateTransformedLot(
        OpenLot template,
        string targetSymbol,
        long quantity,
        decimal allocatedBasis,
        IReadOnlyList<OpenLotBasisComponent> basisComponents,
        decimal factor,
        int outputOrdinal,
        IReadOnlyList<Guid> parentLotIds,
        bool synthesizeIdentity)
    {
        var components = basisComponents.ToArray();
        var openedAt = components.Max(static component => component.OpenedAt);
        var lotId = synthesizeIdentity
            ? CreateTransformedIdentity(
                "lot",
                targetSymbol,
                factor,
                outputOrdinal,
                components,
                parentLotIds)
            : template.LotId;
        var openFillId = synthesizeIdentity
            ? CreateTransformedIdentity(
                "fill",
                targetSymbol,
                factor,
                outputOrdinal,
                components,
                parentLotIds)
            : template.OpenFillId;

        return template with
        {
            LotId = lotId,
            Symbol = targetSymbol,
            Quantity = quantity,
            EntryPrice = allocatedBasis / quantity * QuoteDivisor(template.UnitKind),
            OpenedAt = openedAt,
            OpenFillId = openFillId,
            Notes = BuildTransformedLotNotes(template.Notes, components),
            BasisComponents = components,
            EntryCommission = components.Sum(static component => component.EntryCommission)
        };
    }

    private static Guid CreateTransformedIdentity(
        string identityKind,
        string targetSymbol,
        decimal factor,
        int outputOrdinal,
        IReadOnlyList<OpenLotBasisComponent> components,
        IReadOnlyList<Guid> parentLotIds)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        var componentIdentity = string.Join(
            ",",
            components.Select(component => string.Join(
                ":",
                component.SourceLotId.ToString("N"),
                component.SourceOpenFillId.ToString("N"),
                component.OpenedAt.ToUniversalTime().Ticks.ToString(invariant),
                component.SuccessorQuantity.ToString("G29", invariant),
                component.AllocatedBasis.ToString("G29", invariant))));
        var identity = string.Join(
            "|",
            identityKind,
            targetSymbol.ToUpperInvariant(),
            factor.ToString("G29", invariant),
            outputOrdinal.ToString(invariant),
            string.Join(",", parentLotIds.Select(static id => id.ToString("N"))),
            componentIdentity);
        var hash = Sha256Digest.ComputeBytesUtf8(identity);
        return new Guid(hash.AsSpan(0, 16));
    }

    private static string? BuildTransformedLotNotes(
        string? existingNotes,
        IReadOnlyList<OpenLotBasisComponent> components)
    {
        const string provenancePrefix = "Corporate-action composite from lots ";
        // Notes are a summary of the current components, not an append-only lineage store.
        // Remove only clauses in the exact generated format; retain operator text verbatim.
        // This also repairs repeated clauses retained by older chained transformations.
        var retainedClauses = existingNotes?.Split("; ", StringSplitOptions.None)
            .Where(clause => !IsGeneratedProvenance(clause))
            .ToArray();
        var retainedNotes = retainedClauses is { Length: > 0 }
            ? string.Join("; ", retainedClauses)
            : null;
        if (components.Count < 2)
            return retainedNotes;

        var provenance = provenancePrefix +
            string.Join(
                ", ",
                components
                    .Select(static component => component.SourceLotId)
                    .Distinct()
                    .Select(static id => id.ToString("N")));
        return string.IsNullOrWhiteSpace(retainedNotes)
            ? provenance
            : $"{retainedNotes}; {provenance}";

        static bool IsGeneratedProvenance(string clause) =>
            clause.StartsWith(provenancePrefix, StringComparison.Ordinal) &&
            clause[provenancePrefix.Length..].Split(", ", StringSplitOptions.None)
                .All(static value => value.Length == 32 && Guid.TryParseExact(value, "N", out _));
    }

    private static decimal ComputeLotBasis(LinkedList<OpenLot>? lots) =>
        lots?.Sum(static lot => lot.CostBasis()) ?? 0m;

    private void PostAssetPositionTransformationLedgerEntries(
        AccountState account,
        AssetEvent assetEvent,
        long existingQuantity,
        string targetSymbol,
        decimal retainedBasis,
        decimal fractionalBasis,
        decimal cashInLieu,
        decimal fractionalRealized,
        string? referencePriceSymbol)
    {
        if (_ledger is null)
            return;

        var accountId = account.Account.AccountId;
        var sourceSymbol = assetEvent.Symbol;
        var isShort = existingQuantity < 0;
        var metadata = BuildAssetEventMetadata(
            account,
            assetEvent,
            sourceSymbol,
            targetSymbol,
            existingQuantity,
            cashInLieu,
            "position transformation");

        if (retainedBasis != 0m &&
            !targetSymbol.Equals(sourceSymbol, StringComparison.OrdinalIgnoreCase))
        {
            var sourceAccount = isShort
                ? _chart.Resolve(LedgerAccountRole.ShortSecuritiesPayable, accountId, SimulationKey(sourceSymbol))
                : _chart.Resolve(LedgerAccountRole.Securities, accountId, SimulationKey(sourceSymbol));
            var targetAccount = isShort
                ? _chart.Resolve(LedgerAccountRole.ShortSecuritiesPayable, accountId, SimulationKey(targetSymbol))
                : _chart.Resolve(LedgerAccountRole.Securities, accountId, SimulationKey(targetSymbol));
            IReadOnlyList<(LedgerAccount account, decimal debit, decimal credit)> transferLines =
                isShort
                ?
                [
                    (sourceAccount, retainedBasis, 0m),
                    (targetAccount, 0m, retainedBasis)
                ]
                :
                [
                    (targetAccount, retainedBasis, 0m),
                    (sourceAccount, 0m, retainedBasis)
                ];
            _ledger.PostLines(
                assetEvent.EffectiveAt,
                $"Transfer retained basis {sourceSymbol} -> {targetSymbol} – {account.Account.DisplayName}",
                transferLines,
                metadata);
        }

        if (fractionalBasis == 0m && cashInLieu == 0m)
            return;

        var lines = new List<(LedgerAccount account, decimal debit, decimal credit)>();
        var cashAccount = _chart.Resolve(LedgerAccountRole.Cash, accountId);
        if (isShort)
        {
            if (fractionalBasis > 0m)
                lines.Add((_chart.Resolve(LedgerAccountRole.ShortSecuritiesPayable, accountId, SimulationKey(sourceSymbol)), fractionalBasis, 0m));
            if (cashInLieu < 0m)
                lines.Add((cashAccount, 0m, Math.Abs(cashInLieu)));
            else if (cashInLieu > 0m)
                lines.Add((cashAccount, cashInLieu, 0m));
        }
        else
        {
            if (cashInLieu > 0m)
                lines.Add((cashAccount, cashInLieu, 0m));
            else if (cashInLieu < 0m)
                lines.Add((cashAccount, 0m, Math.Abs(cashInLieu)));
            if (fractionalBasis > 0m)
                lines.Add((_chart.Resolve(LedgerAccountRole.Securities, accountId, SimulationKey(sourceSymbol)), 0m, fractionalBasis));
        }

        if (fractionalRealized > 0m)
            lines.Add((_chart.Resolve(LedgerAccountRole.RealizedGain, accountId), 0m, fractionalRealized));
        else if (fractionalRealized < 0m)
            lines.Add((_chart.Resolve(LedgerAccountRole.RealizedLoss, accountId), Math.Abs(fractionalRealized), 0m));

        var priceEvidence = referencePriceSymbol is null
            ? []
            : MarketDataEvidence?.Invoke(referencePriceSymbol, assetEvent.EffectiveAt) ?? [];
        PostInvestingLedgerLines(
            assetEvent.EffectiveAt,
            $"Cash in lieu {sourceSymbol} -> {targetSymbol} – {account.Account.DisplayName}",
            lines,
            metadata with
            {
                ActivityType = $"asset_event_{assetEvent.EventType.ToString().ToLowerInvariant()}_cash_in_lieu",
                EvidenceReferences = metadata.EvidenceReferences.Concat(priceEvidence).Distinct().ToArray()
            });
    }

    private static void MergeLots(
        Dictionary<string, LinkedList<OpenLot>> store,
        string symbol,
        LinkedList<OpenLot> lots)
    {
        if (lots.Count == 0)
            return;

        if (!store.TryGetValue(symbol, out var existing))
        {
            store[symbol] = new LinkedList<OpenLot>(lots);
            return;
        }

        foreach (var lot in lots)
            existing.AddLast(lot);
    }

    private void RemoveSymbolState(AccountState account, string symbol)
    {
        account.Positions.Remove(symbol);
        account.AvgCost.Remove(symbol);
        account.Lots.Remove(symbol);
        account.ShortLots.Remove(symbol);
        account.RealizedPnl.Remove(symbol);
    }

    private void CleanupSymbolIfFlat(AccountState account, string symbol)
    {
        if (account.Positions.GetValueOrDefault(symbol) != 0)
            return;

        account.Positions.Remove(symbol);
        account.AvgCost.Remove(symbol);

        if (account.Lots.TryGetValue(symbol, out var lots) && lots.Count == 0)
            account.Lots.Remove(symbol);
        if (account.ShortLots.TryGetValue(symbol, out var shortLots) && shortLots.Count == 0)
            account.ShortLots.Remove(symbol);
    }

    private void PostFillLedgerEntries(
        AccountState account,
        FillEvent fill,
        in FillAllocation allocation,
        long existingQty,
        long remaining,
        decimal costBasisRemoved,
        decimal shortOriginalProceeds)
    {
        if (_ledger is null)
            return;

        var ts = fill.FilledAt;
        var symbol = fill.Symbol;
        var accountId = account.Account.AccountId;
        var fillMetadata = BuildAccountMetadata(account, "fill", symbol, fill.OrderId, fill.FillId) with
        {
            EvidenceReferences = MarketDataEvidence?.Invoke(symbol, ts) ?? []
        };

        var currentInputs = Meridian.Contracts.Operations.MarketDataInputEvidenceTags.Freeze(MarketDataInputEvidence?.Invoke(symbol, ts));
        if (currentInputs is null || currentInputs.Count == 0)
            currentInputs = [new(EvidenceIssue: "The current fill has no assessed market-input coverage.")];
        var sourceKey = (accountId.ToUpperInvariant(), symbol.ToUpperInvariant());
        Meridian.Contracts.Operations.MarketDataInputEvidenceHistory retainedInputs;
        if (existingQty == 0)
        {
            retainedInputs = new(currentInputs);
        }
        else
        {
            // The prior history is exclusively this position's, so it is extended in place. A
            // failure after this point already ends the run with the portfolio partly updated.
            if (!_positionInputs.TryGetValue(sourceKey, out var priorInputs) || priorInputs is null)
                priorInputs = new([new(EvidenceIssue: "The opening position has no retained market-input coverage.")]);
            priorInputs.Append(currentInputs);
            retainedInputs = priorInputs;
        }
        var inputTags = Meridian.Contracts.Operations.MarketDataInputEvidenceTags.Create(currentInputs);
        var retainedTags = new Dictionary<string, string>(fillMetadata.Tags ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var tag in inputTags)
            retainedTags[tag.Key] = tag.Value;
        fillMetadata = fillMetadata with { Tags = retainedTags };
        var (unit, multiplier) = _lotConventions.TryGetValue(symbol, out var convention)
            ? convention : (SecurityLotUnitKind.Shares, 1m);

        // Preserve the existing journal ordering, using the very same quantities
        // that moved the lots. The posting and its evidence share one monetary value.
        var price = fill.FillPrice;
        var commission = fill.Commission;
        if (allocation.OpenLong > 0m)
            PostTrade(SecurityTradePostingKind.OpenLong, allocation.OpenLong, null, "Buy", "buy");
        if (allocation.CloseLong > 0m)
            PostTrade(SecurityTradePostingKind.CloseLong, allocation.CloseLong, costBasisRemoved, "Sell", "sell");
        if (allocation.OpenShort > 0m)
            PostTrade(SecurityTradePostingKind.OpenShort, allocation.OpenShort, null, "Short sell", "short_sell");
        if (allocation.CoverShort > 0m)
            PostTrade(SecurityTradePostingKind.CoverShort, allocation.CoverShort, shortOriginalProceeds, "Cover short", "cover_short");

        void PostTrade(SecurityTradePostingKind kind, decimal quantity, decimal? carryingValue, string description, string activity)
        {
            var posting = new SecurityTradePosting(kind, quantity, Money(symbol, quantity, price), carryingValue);
            PostInvestingLedgerLines(ts,
                $"{description} {quantity} {symbol} @ {price:F4} – {account.Account.DisplayName}",
                SecurityTradePostingProjector.Project(posting, SimulationKey(symbol), accountId, _chart),
                PositionMetadata(posting, activity));
        }

        if (commission > 0)
        {
            _ledger.PostLines(
                ts,
                $"Commission – {symbol} order {fill.OrderId} – {account.Account.DisplayName}",
                SecurityTradePostingProjector.Commission(commission, accountId, _chart),
                fillMetadata with { ActivityType = "commission" });
        }

        if (remaining == 0)
            _positionInputs.Remove(sourceKey);
        else
            _positionInputs[sourceKey] = existingQty == 0 ? retainedInputs
                : Math.Sign(existingQty) != Math.Sign(remaining) ? new(currentInputs)
                : retainedInputs;

        JournalEntryMetadata PositionMetadata(SecurityTradePosting posting, string activity)
        {
            var metadata = fillMetadata with { ActivityType = activity };
            if (posting.Kind is SecurityTradePostingKind.CloseLong or SecurityTradePostingKind.CoverShort)
                metadata = SecurityTradePositionEvidence.WithPositionInputHistory(metadata, retainedInputs.Snapshot());
            return SecurityTradePositionEvidence.WithPostings(metadata, [posting], unit, multiplier);
        }
    }

    private void PostInvestingLedgerLines(DateTimeOffset timestamp, string description,
        IReadOnlyList<(LedgerAccount account, decimal debit, decimal credit)> lines, JournalEntryMetadata metadata)
    {
        if (_ledger is null)
            return;
        var journalId = Guid.NewGuid();
        var draft = new JournalEntry(journalId, timestamp, description, lines.Select(line =>
            new LedgerEntry(Guid.NewGuid(), journalId, timestamp, line.account, line.debit, line.credit, description,
                currency: _ledger.Policy?.FunctionalAmount(line.debit, line.credit))
            {
                ChartAccount = _ledger.Policy?.Chart.GetPostingReference(line.account)
            }).ToArray(), metadata);
        _ledger.Post(LedgerCashFlowAttribution.WithClassifiedActivity(draft, LedgerCashFlowCategory.Investing, description));
    }

    private JournalEntryMetadata BuildAccountMetadata(
        AccountState account,
        string activityType,
        string? symbol = null,
        Guid? orderId = null,
        Guid? fillId = null)
        => new(
            ActivityType: activityType,
            Symbol: symbol,
            SecurityId: symbol is null ? null : SecurityIdentity?.Invoke(symbol),
            OrderId: orderId,
            FillId: fillId,
            FinancialAccountId: account.Account.AccountId,
            Institution: account.Account.Institution);

    private AccountState ResolveBrokerageAccount(string? accountId)
    {
        var normalizedAccountId = string.IsNullOrWhiteSpace(accountId)
            ? _defaultBrokerageAccountId
            : accountId.Trim();

        if (!_accounts.TryGetValue(normalizedAccountId, out var account))
            throw new InvalidOperationException($"Account '{normalizedAccountId}' was not configured.");

        if (account.Account.Kind != FinancialAccountKind.Brokerage)
            throw new InvalidOperationException($"Account '{normalizedAccountId}' is not a brokerage account.");

        return account;
    }

    private static decimal ComputeAvgCost(AccountState account, string symbol)
    {
        // Long and short lots never coexist for a symbol (covers consume short lots
        // before a residual buy opens long lots), so a net-short position's average
        // cost is the weighted average short entry price — not zero.
        if (account.Lots.TryGetValue(symbol, out var lots) && lots.Count > 0)
            return WeightedAverageEntryPrice(lots);

        if (account.ShortLots.TryGetValue(symbol, out var shortLots) && shortLots.Count > 0)
            return WeightedAverageEntryPrice(shortLots);

        return 0m;
    }

    private static decimal WeightedAverageEntryPrice(LinkedList<OpenLot> lots)
    {
        var totalQty = 0m;
        var totalCost = 0m;
        foreach (var lot in lots)
        {
            totalQty += lot.Quantity;
            totalCost += lot.CostBasis();
        }

        // CostBasis is money; restate the average in the lots' quote convention (percent of par
        // for face value) so it compares directly with fill and last prices.
        return totalQty == 0 ? 0m : totalCost / totalQty * QuoteDivisor(lots.First!.Value.UnitKind);
    }

    /// <summary>
    /// Realizes P&amp;L for a long position close using the account's configured lot selection method.
    /// Metrics consume the resulting retained closures rather than rebuilding a second lot book.
    /// </summary>
    private static decimal RealiseLots(
        AccountState account,
        string symbol,
        long closeQty,
        decimal sellPrice,
        DateTimeOffset closedAt,
        Guid closeFillId,
        Guid? targetLotId,
        decimal exitCommission)
    {
        if (!account.Lots.TryGetValue(symbol, out var lots))
            return 0m;

        // Build an ordered sequence of lot nodes according to the selection method.
        RecordSpecificIdFallback(account, symbol, lots, closeQty, targetLotId, closeFillId, closedAt);
        var ordered = OrderLots(lots, account.Rules.LotSelection, targetLotId);
        var consumption = LotConsumption.Consume(ordered, closeQty, static node => node.Value.Quantity);
        var relief = LotBasisRelief.Allocate(consumption.Slices,
            static node => node.Value.Quantity, static node => node.Value.CostBasis());

        var realised = 0m;
        var remainingCloseQty = closeQty;

        foreach (var slice in relief)
        {
            var node = slice.Lot;
            var lot = node.Value;
            var quantity = (long)slice.Quantity;
            var lotBasis = lot.CostBasis();
            var basisRemoved = slice.CostBasis;
            var closedEntryPrice = basisRemoved / quantity * QuoteDivisor(lot.UnitKind);
            var entryCommission = TradeAccounting.AllocateSlice(lot.EntryCommission, quantity, lot.Quantity);
            var closeCommission = AllocateCommission(ref exitCommission, quantity, remainingCloseQty);
            remainingCloseQty -= quantity;

            realised += TradeAccounting.RealizedPnl(isShort: false, quantity * sellPrice / QuoteDivisor(lot.UnitKind), basisRemoved);
            account.ClosedLots.Add(new ClosedLot(
                lot.LotId, symbol, quantity, closedEntryPrice, lot.OpenedAt,
                lot.OpenFillId, sellPrice, closedAt, closeFillId, account.Account.AccountId)
            {
                UnitKind = lot.UnitKind,
                Multiplier = lot.Multiplier,
                CostBasis = basisRemoved,
                EntryCommission = entryCommission,
                ExitCommission = closeCommission
            });

            if (slice.ClosesLot)
            {
                lots.Remove(node);
            }
            else
            {
                // Replace lot with reduced quantity, preserve original LotId.
                lots.AddBefore(node, ReduceOpenLot(lot, lot.Quantity - quantity, lotBasis - basisRemoved,
                    lot.EntryCommission - entryCommission));
                lots.Remove(node);
            }
        }

        account.AvgCost[symbol] = ComputeAvgCost(account, symbol);
        return realised;
    }

    private static (decimal realised, decimal shortSaleProceeds) RealiseShortLots(
        AccountState account,
        string symbol,
        long coverQty,
        decimal coverPrice,
        DateTimeOffset closedAt,
        Guid closeFillId,
        Guid? targetLotId,
        decimal exitCommission)
    {
        if (!account.ShortLots.TryGetValue(symbol, out var lots))
            return (0m, coverQty * coverPrice);

        RecordSpecificIdFallback(account, symbol, lots, coverQty, targetLotId, closeFillId, closedAt);
        var ordered = OrderLots(lots, account.Rules.LotSelection, targetLotId);
        var consumption = LotConsumption.Consume(ordered, coverQty, static node => node.Value.Quantity);
        var relief = LotBasisRelief.Allocate(consumption.Slices,
            static node => node.Value.Quantity, static node => node.Value.CostBasis());

        var realised = 0m;
        var shortSaleProceeds = 0m;
        var remainingCloseQty = coverQty;

        foreach (var slice in relief)
        {
            var node = slice.Lot;
            var lot = node.Value;
            var lotClose = (long)slice.Quantity;
            var lotBasis = lot.CostBasis();
            var lotProceeds = slice.CostBasis;
            var closedEntryPrice = lotProceeds / lotClose * QuoteDivisor(lot.UnitKind);
            var entryCommission = TradeAccounting.AllocateSlice(lot.EntryCommission, lotClose, lot.Quantity);
            var closeCommission = AllocateCommission(ref exitCommission, lotClose, remainingCloseQty);
            remainingCloseQty -= lotClose;
            realised += TradeAccounting.RealizedPnl(isShort: true, lotClose * coverPrice / QuoteDivisor(lot.UnitKind), lotProceeds);
            shortSaleProceeds += lotProceeds;

            account.ClosedLots.Add(new ClosedLot(
                lot.LotId, symbol, lotClose, closedEntryPrice, lot.OpenedAt,
                lot.OpenFillId, coverPrice, closedAt, closeFillId, account.Account.AccountId, IsShort: true)
            {
                UnitKind = lot.UnitKind,
                Multiplier = lot.Multiplier,
                CostBasis = lotProceeds,
                EntryCommission = entryCommission,
                ExitCommission = closeCommission
            });

            if (slice.ClosesLot)
            {
                lots.Remove(node);
            }
            else
            {
                lots.AddBefore(node, ReduceOpenLot(lot, lot.Quantity - lotClose, lotBasis - lotProceeds,
                    lot.EntryCommission - entryCommission));
                lots.Remove(node);
            }
        }

        return (realised, shortSaleProceeds);
    }

    private static decimal AllocateCommission(ref decimal remainingCommission, decimal quantity, decimal remainingQuantity)
    {
        var allocated = TradeAccounting.AllocateSlice(remainingCommission, quantity, remainingQuantity);
        remainingCommission -= allocated;
        return allocated;
    }

    private static OpenLot ReduceOpenLot(OpenLot lot, decimal remainingQuantity, decimal remainingBasis,
        decimal remainingCommission)
    {
        OpenLotBasisComponent[] basisComponents = [];
        if (lot.BasisComponents is { Count: > 0 })
        {
            var lotBasis = lot.CostBasis();
            var quantityRatio = remainingQuantity / lot.Quantity;
            var basisRatio = lotBasis == 0m ? quantityRatio : remainingBasis / lotBasis;
            basisComponents = lot.BasisComponents
                .Select(component => component with
                {
                    SuccessorQuantity = component.SuccessorQuantity * quantityRatio,
                    AllocatedBasis = component.AllocatedBasis * basisRatio,
                    EntryCommission = component.EntryCommission * quantityRatio
                })
                .ToArray();
            var last = basisComponents[^1];
            basisComponents[^1] = last with
            {
                SuccessorQuantity = last.SuccessorQuantity +
                    (remainingQuantity - basisComponents.Sum(static component => component.SuccessorQuantity)),
                AllocatedBasis = last.AllocatedBasis +
                    (remainingBasis - basisComponents.Sum(static component => component.AllocatedBasis)),
                EntryCommission = last.EntryCommission +
                    (remainingCommission - basisComponents.Sum(static component => component.EntryCommission))
            };
        }

        return lot with
        {
            Quantity = remainingQuantity,
            EntryPrice = remainingBasis / remainingQuantity * QuoteDivisor(lot.UnitKind),
            BasisComponents = basisComponents,
            EntryCommission = remainingCommission
        };
    }

    /// <summary>
    /// Returns lot nodes in the order they should be consumed for the given
    /// <see cref="LotSelectionMethod"/>. For SpecificId the nominated lot is moved first;
    /// any remaining needed quantity falls back to FIFO. A SpecificId close that names no open lot
    /// is relieved wholly FIFO; <see cref="RecordSpecificIdFallback"/> records it for disclosure.
    /// </summary>
    private static IEnumerable<LinkedListNode<OpenLot>> OrderLots(
        LinkedList<OpenLot> lots,
        LotSelectionMethod method,
        Guid? targetLotId)
    {
        return method switch
        {
            LotSelectionMethod.Lifo => InReliefOrder(lots, LotReliefOrder.Lifo),
            LotSelectionMethod.Hifo => InReliefOrder(lots, LotReliefOrder.Hifo),
            LotSelectionMethod.SpecificId when targetLotId.HasValue =>
                SpecificIdFirst(lots, targetLotId.Value),
            _ => InReliefOrder(lots, LotReliefOrder.Fifo),   // Fifo + SpecificId fallback
        };
    }

    /// <summary>
    /// Records a specific-identification close that <see cref="OrderLots"/> will relieve FIFO
    /// because it names no open lot. The FIFO relief itself is unchanged; recording it lets the
    /// result disclose that the lots relieved are not the lots the method promises. A close that
    /// relieves every open lot (for example a delisting liquidation) is not recorded: with the whole
    /// book relieved, which lot was named cannot change the lots or the basis relieved.
    /// </summary>
    private static void RecordSpecificIdFallback(
        AccountState account,
        string symbol,
        LinkedList<OpenLot> lots,
        decimal closeQty,
        Guid? targetLotId,
        Guid closeFillId,
        DateTimeOffset closedAt)
    {
        if (account.Rules.LotSelection != LotSelectionMethod.SpecificId || lots.Count == 0)
            return;
        if (closeQty >= lots.Sum(static lot => lot.Quantity))
            return;

        SpecificIdFallbackReason? reason = targetLotId is not { } target
            ? SpecificIdFallbackReason.NoTargetLotId
            : lots.Any(lot => lot.LotId == target) ? null : SpecificIdFallbackReason.TargetLotNotOpen;
        if (reason is { } fallback)
            account.SpecificIdFallbacks.Add(new SpecificIdLotFallback(
                account.Account.AccountId, symbol, closeFillId, closedAt, fallback));
    }

    // Lot ids here are random per run, so ties resolve by opening time to keep runs repeatable.
    private static IEnumerable<LinkedListNode<OpenLot>> InReliefOrder(LinkedList<OpenLot> lots, LotReliefOrder order) =>
        LotReliefOrdering.ByOpeningTime(
            lots.EnumerateNodes(), order, static node => node.Value.OpenedAt,
            static node => node.Value.CostBasis() / node.Value.Quantity);

    private static IEnumerable<LinkedListNode<OpenLot>> SpecificIdFirst(LinkedList<OpenLot> lots, Guid targetLotId)
    {
        var target = lots.EnumerateNodes().FirstOrDefault(n => n.Value.LotId == targetLotId);
        if (target is not null)
            yield return target;
        foreach (var node in InReliefOrder(lots, LotReliefOrder.Fifo).Where(n => n.Value.LotId != targetLotId))
            yield return node;
    }

    private readonly record struct PositionTransformationResult(
        decimal CashInLieu,
        decimal FractionalUnits,
        decimal BasisDisposed,
        decimal RealizedPnl,
        decimal EntryCommissionDisposed);

    private sealed class AccountState(FinancialAccount account)
    {
        public FinancialAccount Account { get; } = account;
        public FinancialAccountRules Rules { get; } = account.Rules ?? new FinancialAccountRules();
        public decimal Cash { get; set; } = account.InitialCash;
        public decimal MarginBalance { get; set; }
        public Dictionary<string, LinkedList<OpenLot>> Lots { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, LinkedList<OpenLot>> ShortLots { get; } = new(StringComparer.OrdinalIgnoreCase);
        public AppendOnlyHistory<ClosedLot> ClosedLots { get; } = new();
        public Dictionary<string, long> Positions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, decimal> AvgCost { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, decimal> RealizedPnl { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<Guid, (decimal Amount, long Shares)> DividendEntitlements { get; } = new();
        public List<PendingSettlement> PendingSettlements { get; } = [];
        public List<SpecificIdLotFallback> SpecificIdFallbacks { get; } = [];
        public decimal UnsettledProceeds => PendingSettlements.Sum(static pending => pending.Amount);
    }
}
