using System.Collections.Concurrent;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution.Interfaces;
using Meridian.Execution.Events;
using Meridian.Execution.Margin;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using Meridian.Ledger;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Execution.Services;

/// <summary>
/// Tracks cash, positions, and realised P&amp;L for a paper trading session.
/// Supports both single-account (backward-compatible) and multi-account modes.
/// Optionally posts double-entry journal entries to a <see cref="Ledger"/> after each fill.
/// </summary>
public sealed partial class PaperTradingPortfolio : IMultiAccountPortfolioState, IPositionAccountingEvidenceSource
{
    /// <summary>Key used for the default / backwards-compatible account.</summary>
    public const string DefaultAccountId = "default";

    /// <summary>Identity of this in-memory book; a new portfolio starts a new economic history.</summary>
    public Guid BookId { get; } = Guid.NewGuid();

    private readonly string _primaryAccountId = DefaultAccountId;
    public string PrimaryAccountId => _primaryAccountId;
    private readonly Meridian.Ledger.Ledger? _ledger;
    private readonly Dictionary<Guid, PaperFinancingCharge> _financingCharges = [];
    private readonly IChartOfAccounts _chartOfAccounts = StandardChartOfAccounts.Instance;
    private readonly bool _scopeLedgerAccounts;
    private readonly ILivePositionCorporateActionAdjuster? _corporateActionAdjuster;
    private readonly PositionLotSelectionMethod _lotSelectionMethod;

    /// <summary>
    /// The relief method every closing fill in this portfolio applies. It is fixed at
    /// construction; an order carries no lot instruction that could override it.
    /// </summary>
    public PositionLotSelectionMethod LotSelectionMethod => _lotSelectionMethod;
    private readonly Lock _lock = new();

    // Multi-account state — the default account always exists at key DefaultAccountId.
    private readonly Dictionary<string, AccountState> _accounts =
        new(StringComparer.OrdinalIgnoreCase);

    // ─── Constructors ────────────────────────────────────────────────────────

    /// <summary>
    /// Single-account initialiser.
    /// Creates one brokerage account with id <see cref="DefaultAccountId"/>.
    /// </summary>
    public PaperTradingPortfolio(
        decimal initialCash,
        Meridian.Ledger.Ledger? ledger = null,
        ILivePositionCorporateActionAdjuster? corporateActionAdjuster = null,
        PositionLotSelectionMethod lotSelectionMethod = PositionLotSelectionMethod.Fifo)
        : this(initialCash, ledger, corporateActionAdjuster, lotSelectionMethod, DateTimeOffset.UtcNow)
    {
    }

    /// <summary>Rebuilds a retained session without moving its opening capital to replay time.</summary>
    internal PaperTradingPortfolio(decimal initialCash, Meridian.Ledger.Ledger? ledger, DateTimeOffset openingTimestamp)
        : this(initialCash, ledger, null, PositionLotSelectionMethod.Fifo, openingTimestamp)
    {
    }

    private PaperTradingPortfolio(
        decimal initialCash,
        Meridian.Ledger.Ledger? ledger,
        ILivePositionCorporateActionAdjuster? corporateActionAdjuster,
        PositionLotSelectionMethod lotSelectionMethod,
        DateTimeOffset openingTimestamp)
    {
        if (initialCash < 0)
            throw new ArgumentOutOfRangeException(nameof(initialCash), "Initial cash must be non-negative.");

        _ledger = ledger;
        _positionEvidenceCutoff = openingTimestamp;
        _corporateActionAdjuster = corporateActionAdjuster;
        _lotSelectionMethod = lotSelectionMethod;

        var defaultAccount = new AccountState(
            DefaultAccountId, "Default Paper Account", AccountKind.Brokerage, initialCash, syncRoot: _lock);
        _accounts[DefaultAccountId] = defaultAccount;

        if (ledger is not null && initialCash > 0)
        {
            ledger.PostLines(
                openingTimestamp,
                "Initial capital — paper trading session",
                [
                    (_chartOfAccounts.Resolve(LedgerAccountRole.Cash), initialCash, 0m),
                    (_chartOfAccounts.Resolve(LedgerAccountRole.Capital), 0m, initialCash),
                ]);
        }
    }

    /// <summary>
    /// Multi-account initialiser.  Each entry in <paramref name="accounts"/> is registered
    /// with its own cash balance, kind, and display name.
    /// The first entry becomes the <em>primary</em> account (equivalent of <see cref="DefaultAccountId"/>
    /// for single-account callers).
    /// </summary>
    /// <param name="accounts">At least one account must be supplied.</param>
    /// <param name="ledger">Optional shared ledger.</param>
    /// <param name="corporateActionAdjuster">Optional corporate-action adjuster.</param>
    public PaperTradingPortfolio(
        IReadOnlyList<AccountDefinition> accounts,
        Meridian.Ledger.Ledger? ledger = null,
        ILivePositionCorporateActionAdjuster? corporateActionAdjuster = null,
        PositionLotSelectionMethod lotSelectionMethod = PositionLotSelectionMethod.Fifo)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        if (accounts.Count == 0)
            throw new ArgumentException("At least one account must be supplied.", nameof(accounts));

        // Validate the entire definition before posting opening balances.
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in accounts)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.AccountId);
            if (definition.AccountId != definition.AccountId.Trim())
                throw new ArgumentException("Paper account identities cannot contain surrounding whitespace.", nameof(accounts));
            if (!ids.Add(definition.AccountId))
                throw new ArgumentException($"Duplicate paper account '{definition.AccountId}'.", nameof(accounts));
            if (definition.InitialCash < 0m)
                throw new ArgumentOutOfRangeException(nameof(accounts), "Initial cash must be non-negative.");
        }
        _ledger = ledger;
        _scopeLedgerAccounts = true;
        _corporateActionAdjuster = corporateActionAdjuster;
        _lotSelectionMethod = lotSelectionMethod;

        _primaryAccountId = accounts[0].AccountId;
        foreach (var def in accounts)
        {
            _accounts[def.AccountId] = new AccountState(
                def.AccountId, def.DisplayName, def.Kind, def.InitialCash,
                def.MarginType, def.MarginModel, syncRoot: _lock);

            if (ledger is not null && def.InitialCash > 0)
            {
                ledger.PostLines(
                    DateTimeOffset.UtcNow,
                    $"Initial capital — {def.DisplayName}",
                    [
                        (_chartOfAccounts.Resolve(LedgerAccountRole.Cash, def.AccountId), def.InitialCash, 0m),
                        (_chartOfAccounts.Resolve(LedgerAccountRole.Capital, def.AccountId), 0m, def.InitialCash),
                    ]);
            }
        }
    }

    // ─── IPortfolioState (aggregate across all accounts) ────────────────────

    /// <inheritdoc />
    public decimal Cash
    {
        get { lock (_lock) { return _accounts.Values.Sum(static a => a.Cash); } }
    }

    /// <summary>Total margin borrowed (long positions) across all accounts (0 for all-cash portfolios).</summary>
    public decimal MarginBalance
    {
        get { lock (_lock) { return _accounts.Values.Sum(static a => a.MarginBalance); } }
    }

    /// <summary>Total short margin collateral held across all accounts.</summary>
    public decimal ShortMarginCollateral
    {
        get { lock (_lock) { return _accounts.Values.Sum(static a => a.ShortMarginCollateral); } }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Uses signed market values so short positions reduce portfolio value as the
    /// liability they are, and adds back short margin collateral held at the broker
    /// (deducted from cash at short entry but still owned by the trader).
    /// </remarks>
    public decimal PortfolioValue
    {
        get
        {
            lock (_lock)
            {
                return _accounts.Values.Sum(static a =>
                    a.Cash
                    + a.Positions.Values.Sum(static p => p.SignedMarketValue)
                    - a.MarginBalance
                    + a.ShortMarginCollateral);
            }
        }
    }

    /// <inheritdoc />
    public decimal UnrealisedPnl
    {
        get { lock (_lock) { return _accounts.Values.Sum(static a => a.Positions.Values.Sum(static p => p.UnrealisedPnl)); } }
    }

    /// <inheritdoc />
    public decimal RealisedPnl
    {
        get { lock (_lock) { return _accounts.Values.Sum(static a => a.RealisedPnl); } }
    }

    /// <inheritdoc />
    /// <remarks>Aggregates positions across all accounts; same-symbol positions are netted.</remarks>
    public IReadOnlyDictionary<string, IPosition> Positions
    {
        get
        {
            lock (_lock)
            {
                if (_canonicalAccountingRequired)
                    return _accounts[_primaryAccountId].Positions.ToDictionary(pair => pair.Key,
                        pair => (IPosition)pair.Value.ToExecutionPosition(), StringComparer.OrdinalIgnoreCase);

                // Carry the unrounded quantity beside the whole-share one: position limits and
                // ownership attribution are decimal, and truncating here let a 0.9-share
                // holding read as 0 against a share cap. Cost basis is weighted by each
                // account's absolute exact quantity, and realised P&L is the symbol's own
                // (never the account total, which would repeat once per held symbol).
                var netted = new Dictionary<string, (long qty, decimal exactQty, decimal basisWeight, decimal weightedBasis, decimal firstBasis, decimal unrealised, decimal realised, decimal multiplier, PositionPriceQuotation quotation)>(
                    StringComparer.OrdinalIgnoreCase);

                foreach (var account in _accounts.Values)
                {
                    foreach (var pos in account.Positions.Values)
                    {
                        var weight = Math.Abs(pos.Quantity);
                        if (netted.TryGetValue(pos.Symbol, out var existing))
                        {
                            netted[pos.Symbol] = (
                                existing.qty + (long)pos.Quantity,
                                existing.exactQty + pos.Quantity,
                                existing.basisWeight + weight,
                                existing.weightedBasis + (pos.ReportedCostBasis * weight),
                                existing.firstBasis,
                                existing.unrealised + pos.UnrealisedPnl,
                                existing.realised + pos.RealisedPnl,
                                existing.multiplier,
                                // Quotes are per symbol: a face-value fill in any account makes
                                // the symbol's quotes percent of par.
                                pos.UsesFaceValuePricing ? PositionPriceQuotation.PercentOfPar : existing.quotation);
                        }
                        else
                        {
                            netted[pos.Symbol] = (
                                (long)pos.Quantity,
                                pos.Quantity,
                                weight,
                                pos.ReportedCostBasis * weight,
                                pos.ReportedCostBasis,
                                pos.UnrealisedPnl,
                                pos.RealisedPnl,
                                pos.EconomicMultiplier,
                                pos.UsesFaceValuePricing ? PositionPriceQuotation.PercentOfPar : PositionPriceQuotation.PerUnit);
                        }
                    }
                }

                return netted.ToDictionary(
                    static kv => kv.Key,
                    static kv => (IPosition)new ExecutionPosition(
                        kv.Key,
                        kv.Value.qty,
                        kv.Value.basisWeight == 0m ? kv.Value.firstBasis : kv.Value.weightedBasis / kv.Value.basisWeight,
                        kv.Value.unrealised,
                        kv.Value.realised)
                    {
                        ExactQuantity = kv.Value.exactQty,
                        // The multiplier this view's UnrealizedPnl was computed with, so readers
                        // that recover a mark or value from quote × quantity × multiplier agree
                        // with the book (1 for shares and notional-model futures).
                        ContractMultiplier = kv.Value.multiplier,
                        MarkQuotation = kv.Value.quotation
                    },
                    StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    // ─── IMultiAccountPortfolioState ────────────────────────────────────────

    /// <inheritdoc />
    public IReadOnlyList<IAccountPortfolio> Accounts
    {
        get { lock (_lock) { return _accounts.Values.Cast<IAccountPortfolio>().ToArray(); } }
    }

    /// <inheritdoc />
    public IAccountPortfolio? GetAccount(string accountId)
    {
        lock (_lock)
        {
            return _accounts.TryGetValue(accountId, out var acc) ? acc : null;
        }
    }

    /// <summary>
    /// Returns aggregate open positions across all accounts for legacy single-account callers.
    /// </summary>
    public IReadOnlyList<IPosition> GetPositions() => Positions.Values.ToArray();

    /// <inheritdoc />
    public MultiAccountPortfolioSnapshot GetAggregateSnapshot()
    {
        lock (_lock)
        {
            var snapshots = _accounts.Values
                .Select(static a => a.TakeSnapshot())
                .ToArray();

            return MultiAccountPortfolioSnapshot.FromAccounts(snapshots);
        }
    }

    /// <summary>
    /// Returns the current open lots for a symbol in the default account.
    /// </summary>
    public IReadOnlyList<PositionLotEntry> GetPositionLots(string symbol)
    {
        lock (_lock)
        {
            if (!_accounts.TryGetValue(_primaryAccountId, out var account) ||
                !account.Positions.TryGetValue(symbol, out var position))
            {
                return [];
            }

            return position.GetLots();
        }
    }

    // ─── Per-account snapshot convenience ───────────────────────────────────

    /// <summary>
    /// Returns a detailed snapshot for a single account.
    /// Returns <see langword="null"/> when the account does not exist.
    /// </summary>
    public ExecutionAccountDetailSnapshot? GetAccountSnapshot(string accountId)
    {
        lock (_lock)
        {
            return _accounts.TryGetValue(accountId, out var acc) ? acc.TakeSnapshot() : null;
        }
    }

    /// <summary>
    /// Returns detailed snapshots for all tracked accounts.
    /// </summary>
    public IReadOnlyList<ExecutionAccountDetailSnapshot> GetAllAccountSnapshots()
    {
        lock (_lock)
        {
            return _accounts.Values.Select(static a => a.TakeSnapshot()).ToArray();
        }
    }

    // ─── Margin maintenance / status ─────────────────────────────────────────

    /// <summary>
    /// Evaluates the current maintenance-margin health of one account given a set of
    /// current market prices, and returns a <see cref="MarginCallStatus"/> indicating
    /// whether a margin call is in effect.
    /// </summary>
    /// <param name="accountId">Account to evaluate.</param>
    /// <param name="prices">
    ///     Current market prices keyed by symbol (case-insensitive).
    ///     Every open position must have a price; margin is not evaluated on a partial feed.
    /// </param>
    /// <returns>
    ///     A <see cref="MarginCallStatus"/> for the account.
    ///     Returns <see cref="MarginCallStatus.NoMarginRequired"/> for cash accounts or
    ///     accounts with no open positions.
    /// </returns>
    /// <exception cref="MarginPriceUnavailableException">
    ///     An open position has no entry in <paramref name="prices"/>. Skipping it would
    ///     understate the requirement, so the check fails closed instead.
    /// </exception>
    public MarginCallStatus CheckMarginStatus(
        string accountId,
        IReadOnlyDictionary<string, decimal> prices)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentNullException.ThrowIfNull(prices);

        lock (_lock)
        {
            if (!_accounts.TryGetValue(accountId, out var account))
                return MarginCallStatus.NoMarginRequired(accountId);

            if (account.MarginModel is null || account.Positions.Count == 0)
                return MarginCallStatus.NoMarginRequired(accountId);

            var marginBorrowed = account.Positions.Values.Sum(static p => p.MarginBorrowed);
            // Variation-margin futures carry no initial margin here (none is modelled yet) and
            // hold no notional: only their unsettled change since the last settlement is equity.
            var effectiveCash = account.Cash - marginBorrowed
                + account.Positions.Values.Where(static p => p.UsesVariationMargin).Sum(static p => p.SignedMarketValue);
            var executionPositions = account.Positions.Where(static kv => !kv.Value.UsesVariationMargin).ToDictionary(
                kv => kv.Key,
                // The margin models size a position as quantity × ContractMultiplier. Cash, loan
                // and collateral here move at the position's money scale (the contract multiplier
                // for premium contracts, 1 for futures and legacy 1x positions), so the margin view
                // carries that scale; otherwise a 100x option loan would be measured against a 1x
                // holding, or a 1x futures holding against a 50x requirement.
                kv => kv.Value.ToExecutionPosition() with { ContractMultiplier = kv.Value.EconomicMultiplier },
                StringComparer.OrdinalIgnoreCase);

            // Computed first so a missing price fails closed before any per-position result.
            var portfolioReq = account.MarginModel.CalculatePortfolioRequirement(
                executionPositions,
                prices,
                effectiveCash);

            // Net equity at the SUPPLIED prices (long MV − short MV + cash), the same snapshot the
            // portfolio requirement used. The account's stored marks may be stale, and a
            // per-position view priced differently could miss a call the portfolio view reports.
            var equity = effectiveCash + portfolioReq.NotionalValue;

            var posRequirements = new List<MarginRequirement>();
            foreach (var (symbol, pos) in executionPositions)
            {
                // Open positions are guaranteed a price by the portfolio check above; only a
                // net-flat shared-book entry can be absent here, and it carries no requirement.
                if (!prices.TryGetValue(symbol, out var px))
                    continue;

                posRequirements.Add(account.MarginModel.CalculateForPosition(pos, px, equity));
            }

            var isCall = portfolioReq.IsMarginCall;
            var deficiency = isCall ? Math.Abs(portfolioReq.ExcessLiquidity) : 0m;

            return new MarginCallStatus(accountId, portfolioReq, posRequirements, isCall, deficiency);
        }
    }


    /// <summary>
    /// Returns the portfolio-level <see cref="MarginRequirement"/> for the specified account.
    /// Returns a zeroed requirement for cash accounts or accounts with no margin model.
    /// </summary>
    public MarginRequirement GetMarginRequirement(
        string accountId,
        IReadOnlyDictionary<string, decimal> prices)
        => CheckMarginStatus(accountId, prices).PortfolioRequirement;

    // ─── Fill application ────────────────────────────────────────────────────

    /// <summary>
    /// Applies a fill to the <see cref="DefaultAccountId"/> account (single-account path).
    /// </summary>
    public void ApplyFill(ExecutionReport report) => ApplyFill(_primaryAccountId, report);

    /// <summary>
    /// Applies a fill to the default account while recording the fund account that owns it
    /// and the contract multiplier it carries. The attribution lets a shared execution book be
    /// read per fund and keeps a derivative position's exposure from being measured as if each
    /// contract were one share. For options the multiplier also scales the money: cash, ledger,
    /// lot basis, market value and P&amp;L move at quote × quantity × multiplier, while the stored
    /// cost basis stays a per-unit quote. Futures settle daily variation margin instead: no
    /// notional moves, only price changes scaled by the multiplier (see
    /// <c>ApplyVariationMarginFill</c> and <see cref="ApplyVariationMarginSettlement"/>).
    /// </summary>
    public void ApplyFill(
        ExecutionReport report,
        string? ownerAccountId,
        decimal contractMultiplier = 1m,
        bool usesFaceValuePercentageOfPar = false)
        => ApplyFill(_primaryAccountId, report, ownerAccountId, contractMultiplier, usesFaceValuePercentageOfPar);

    /// <summary>
    /// Applies a fill to a specific <paramref name="accountId"/>.
    /// When the account does not exist it is ignored (no-op).
    /// </summary>
    public void ApplyFill(string accountId, ExecutionReport report)
        => ApplyFill(accountId, report, ownerAccountId: null);

    /// <inheritdoc cref="ApplyFill(string, ExecutionReport)"/>
    /// <remarks>
    /// When <paramref name="usesFaceValuePercentageOfPar"/> is set, the report's quantity is
    /// face value and its clean price is quoted as a percentage of par. The price is converted
    /// to dollars per unit of face before any cash, cost-basis, or ledger math runs — 100,000
    /// face at 101.25 moves $101,250, not $10,125,000 — so the position's stored cost basis and
    /// market price are held in per-unit dollar terms for these instruments.
    /// </remarks>
    public void ApplyFill(
        string accountId,
        ExecutionReport report,
        string? ownerAccountId,
        decimal contractMultiplier = 1m,
        bool usesFaceValuePercentageOfPar = false)
        => ApplyFillCore(accountId, report, ownerAccountId, contractMultiplier, usesFaceValuePercentageOfPar);

    /// <summary>Captures exact fill economics under the same lock as the portfolio mutation.</summary>
    internal PaperFillAccountingResult ApplyFillWithAccountingEvidence(
        ExecutionReport report,
        string? ownerAccountId,
        decimal contractMultiplier = 1m,
        bool usesFaceValuePercentageOfPar = false)
        => ApplyFillCore(_primaryAccountId, report, ownerAccountId, contractMultiplier, usesFaceValuePercentageOfPar);

    private PaperFillAccountingResult ApplyFillCore(
        string accountId,
        ExecutionReport report,
        string? ownerAccountId,
        decimal contractMultiplier,
        bool usesFaceValuePercentageOfPar,
        int accountingEvidenceVersion = 1)
    {
        ArgumentNullException.ThrowIfNull(report);

        if (report.ReportType is not (ExecutionReportType.Fill or ExecutionReportType.PartialFill))
            return new PaperFillAccountingResult(null, 0m, Cash);

        if (report.FillPrice is null || report.FilledQuantity <= 0)
            return new PaperFillAccountingResult(null, 0m, Cash);
        if (report.FillPrice <= 0m)
            throw new ArgumentOutOfRangeException(nameof(report), "Fill price must be positive.");
        if (report.Side is not (OrderSide.Buy or OrderSide.Sell))
            throw new ArgumentOutOfRangeException(nameof(report), "Fill side must be buy or sell.");
        if (report.Commission is < 0m || report.Fees is < 0m || report.SlippageCost is < 0m)
            throw new ArgumentOutOfRangeException(nameof(report), "Fill costs must be non-negative.");

        var signedQty = report.Side == OrderSide.Buy
            ? report.FilledQuantity
            : -report.FilledQuantity;

        // Explicit transaction costs (commission, regulatory fees, and modeled slippage)
        // all charge cash and book to commission expense so paper economics reflect them.
        var explicitCosts = (report.Commission ?? 0m) + (report.Fees ?? 0m) + (report.SlippageCost ?? 0m);

        // The report's own stamp is authoritative alongside the caller's parameter: the OMS
        // stamps live increments, and durable session records replay those same reports after
        // a restart, when no caller is left to supply the classification.
        var faceValueSizing = usesFaceValuePercentageOfPar || report.UsesFaceValuePercentageOfPar;

        var multiplier = report.LotMultiplier ?? contractMultiplier;
        if (multiplier <= 0m)
            throw new ArgumentOutOfRangeException(nameof(contractMultiplier), "Lot multiplier must be positive.");
        var assetClassResolved = SecurityAssetClassCatalog.TryResolveLabel(report.AssetClass, out var descriptor);
        var lotUnit = report.LotUnitKind
            ?? (faceValueSizing ? SecurityLotUnitKind.FaceValue
                : assetClassResolved ? descriptor!.LotUnit
                : report.OptionContract is not null || multiplier != 1m ? SecurityLotUnitKind.Contracts
                : SecurityLotUnitKind.Shares); // Legacy symbol-only reports explicitly assume shares.
        if (!Enum.IsDefined(lotUnit))
            throw new ArgumentOutOfRangeException(nameof(report), "Lot denomination must be a defined unit.");

        // A stamped fill replays on exactly the model it was booked on; an unstamped live fill
        // resolves it now (and the OMS stamps the increment before it is persisted).
        var variationMargin = ResolveVariationMargin(report, faceValueSizing, assetClassResolved ? descriptor : null);
        var economicMultiplier = report.BookedMoneyMultiplier
            ?? ResolveEconomicMultiplier(report, multiplier, faceValueSizing, assetClassResolved ? descriptor : null, variationMargin);
        if (economicMultiplier <= 0m)
            throw new ArgumentOutOfRangeException(nameof(report), "Booked money multiplier must be positive.");

        // A percentage of par is a fraction of par: convert once here so every downstream
        // lot, cost-basis, cash, and ledger computation shares one per-unit dollar price.
        var fillPrice = faceValueSizing
            ? report.FillPrice.Value / 100m
            : report.FillPrice.Value;

        lock (_lock)
        {
            if (!_accounts.TryGetValue(accountId, out var account))
                return new PaperFillAccountingResult(null, 0m, _accounts.Values.Sum(static entry => entry.Cash));

            if (_canonicalAccountingRequired && !_canonicalAccountingInitialized)
                throw new InvalidOperationException("Canonical accounting recovery must complete before paper fills are applied.");
            if (_canonicalAccountingRequired)
            {
                if (contractMultiplier != 1m || multiplier != 1m || economicMultiplier != 1m || variationMargin
                    || faceValueSizing || lotUnit != SecurityLotUnitKind.Shares || account.MarginModel is not null)
                    throw new InvalidOperationException("Canonical paper fills support fully funded unit cash equities without financing or variation margin only.");
                var refusal = ValidateCanonicalFunding(new OrderRequest
                {
                    Symbol = report.Symbol,
                    Side = report.Side,
                    Type = OrderType.Market,
                    Quantity = report.FilledQuantity,
                    LimitPrice = fillPrice
                }, explicitCosts);
                if (refusal is not null)
                    throw new InvalidOperationException(refusal);
            }
            FollowSecurityRename(account, report);
            account.Positions.TryGetValue(report.Symbol, out var previousPosition);
            var requiresAccountingReclassification = previousPosition?.RequiresAccountingReclassification == true;
            var canCertifyOwnership = !requiresAccountingReclassification
                && CanCertifyAccountingOwner(account, previousPosition, ownerAccountId);
            var capture = new FillAccountingCapture();
            var quantityBefore = previousPosition?.Quantity ?? 0m;
            var hadPreviousExposure = previousPosition is not null &&
                (previousPosition.Quantity != 0m || previousPosition.HasOwnerExposure);
            var currentInputs = Meridian.Contracts.Operations.MarketDataInputEvidenceTags.Freeze(report.MarketDataEvidence);
            var closesExisting = quantityBefore != 0m && Math.Sign(quantityBefore) != Math.Sign(signedQty);
            var openingInputs = previousPosition?.OpeningMarketDataEvidence;
            var resultInputs = closesExisting
                ? Meridian.Contracts.Operations.MarketDataInputEvidenceTags.Freeze(
                    (openingInputs is { Count: > 0 } ? openingInputs : new Meridian.Contracts.Operations.MarketDataInputEvidence[] { new() })
                    .Concat(currentInputs is { Count: > 0 } ? currentInputs : new Meridian.Contracts.Operations.MarketDataInputEvidence[] { new() }).ToArray())
                : currentInputs;
            var purchasedAccruedBefore = previousPosition?.PurchasedAccruedInterest ?? 0m;
            ApplyFillToAccount(account, report.Symbol, signedQty, fillPrice,
                explicitCosts, report.Timestamp, report.OrderId,
                ownerAccountId, multiplier, faceValueSizing, lotUnit, economicMultiplier, variationMargin, capture,
                _canonicalAccountingRequired ? PaperSessionFillRecord.ComputeCanonicalFillId(report) : null,
                LedgerSecurityId(report), strictSecurityIdentity: report.SecurityId is { } stated && stated != Guid.Empty);
            var (accruedInterest, accruedRelieved) = ApplyAccruedInterestSettlement(
                account, report, faceValueSizing, signedQty, quantityBefore, purchasedAccruedBefore);

            if (account.Positions.TryGetValue(report.Symbol, out var remainingPosition))
            {
                var crossedIntoNewExposure = quantityBefore != 0m && remainingPosition.Quantity != 0m
                    && Math.Sign(quantityBefore) != Math.Sign(remainingPosition.Quantity);
                remainingPosition.RetainAccountingIdentity(report.AccountingSecurityId, report.AccountingRunId,
                    PaperSessionFillRecord.ComputeCanonicalFillId(report), report.Timestamp,
                    opensNewHistory: !hadPreviousExposure || crossedIntoNewExposure);
                if (!closesExisting || remainingPosition.Quantity != 0m
                    && Math.Sign(quantityBefore) != Math.Sign(remainingPosition.Quantity))
                {
                    var priorInputs = quantityBefore != 0m && !closesExisting
                        && openingInputs is not { Count: > 0 }
                        ? new Meridian.Contracts.Operations.MarketDataInputEvidence[] { new() }
                        : openingInputs ?? new Meridian.Contracts.Operations.MarketDataInputEvidence[0];
                    remainingPosition.OpeningMarketDataEvidence = Meridian.Contracts.Operations.MarketDataInputEvidenceTags.Freeze(
                        (closesExisting ? [] : priorInputs)
                        .Concat(currentInputs is { Count: > 0 } ? currentInputs : new Meridian.Contracts.Operations.MarketDataInputEvidence[] { new() }).ToArray());
                }
                // Version-zero fills carry no verified authoritative accounting receipt.
                // Historical durable shorts also credited Securities instead of a liability.
                // If a blocked fill flips into a residual, that opening was withheld too,
                // so the restriction persists until the position is genuinely flat.
                remainingPosition.RequiresAccountingReclassification = remainingPosition.Quantity != 0m
                    && (requiresAccountingReclassification
                        || !canCertifyOwnership
                        || (accountingEvidenceVersion == 0 && !variationMargin));
            }

            RetainAccountingEvidenceCutoff(report.Timestamp);

            var evidence = new TradeFillAccountingEvidence(
                Closing: capture.Closing,
                Opening: capture.Opening,
                Fees: report.Fees ?? 0m,
                SlippageCost: report.SlippageCost ?? 0m,
                ShortCollateralHeld: capture.ShortCollateralHeld,
                ShortCollateralReleased: capture.ShortCollateralReleased,
                SettlesVariationMargin: variationMargin,
                VariationMarginPnl: capture.VariationMarginPnl,
                FinancialAccountId: _scopeLedgerAccounts ? account.AccountId : NormalizeOptional(ownerAccountId))
            {
                QuantityUnit = lotUnit,
                LotMultiplier = multiplier,
                AccruedInterest = accruedInterest,
                AccruedInterestRelieved = accruedRelieved
            };
            return new PaperFillAccountingResult(
                canCertifyOwnership ? evidence : null,
                evidence.RealizedPnl,
                _accounts.Values.Sum(static entry => entry.Cash))
            { MarketDataEvidence = resultInputs };
        }
    }

    /// <summary>
    /// Applies a fill read back from a durable paper-session record. A record stamped with
    /// <see cref="ExecutionReport.BookedMoneyMultiplier"/> replays at exactly that scale. A record
    /// without the stamp was written before this book scaled contract premiums and booked its cash
    /// at 1×, so it replays at 1× rather than being silently reinterpreted. Likewise a record
    /// without <see cref="ExecutionReport.BookedVariationMargin"/> was booked on the notional model
    /// and replays on it, even when it is a futures fill.
    /// </summary>
    internal void ApplyRecordedFill(ExecutionReport report)
        => ApplyRecordedFill(report, accountingEvidenceVersion: 0);

    /// <summary>
    /// Restores the retained accounting treatment without changing the broker execution report.
    /// Version-zero positions require reviewed accounting evidence before typed posting.
    /// </summary>
    internal void ApplyRecordedFill(
        ExecutionReport report,
        int accountingEvidenceVersion,
        string? ownerAccountId = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (accountingEvidenceVersion is not (0 or 1))
            throw new ArgumentOutOfRangeException(nameof(accountingEvidenceVersion), "Unsupported retained accounting evidence version.");

        ApplyFillCore(_primaryAccountId, report with
        {
            BookedMoneyMultiplier = report.BookedMoneyMultiplier ?? 1m,
            BookedVariationMargin = report.BookedVariationMargin ?? false
        }, ownerAccountId, contractMultiplier: 1m, usesFaceValuePercentageOfPar: false,
            accountingEvidenceVersion: accountingEvidenceVersion);
    }

    /// <summary>
    /// The money multiplier an open position in the default account was booked at, or
    /// <see langword="null"/> when nothing is held in <paramref name="symbol"/>. A fill that
    /// adds to or closes that position must use the same scale: a session restored from records
    /// written before premiums were scaled holds 1x positions, and continuing them at 1x until
    /// they are flat keeps every lot, cash movement and replay consistent. A flat entry kept only
    /// for its fund attribution holds nothing, so it has no scale to continue: the next fill
    /// opens at its own scale (see <see cref="PaperPosition.ResetMoneyScale"/>).
    /// </summary>
    internal decimal? GetOpenMoneyMultiplier(string symbol)
    {
        lock (_lock)
        {
            return _accounts.TryGetValue(_primaryAccountId, out var account)
                && account.Positions.TryGetValue(symbol, out var pos)
                && pos.Quantity != 0m
                    ? pos.EconomicMultiplier
                    : null;
        }
    }

    /// <summary>
    /// Whether an open position in the default account is booked under daily variation margin, or
    /// <see langword="null"/> when nothing is held in <paramref name="symbol"/>. Like the money
    /// scale, a fill that adds to or closes a position continues on its model, so a futures
    /// position restored from notional-model records stays on that model until it is flat.
    /// </summary>
    internal bool? GetOpenVariationMargin(string symbol)
    {
        lock (_lock)
        {
            return _accounts.TryGetValue(_primaryAccountId, out var account)
                && account.Positions.TryGetValue(symbol, out var pos)
                && pos.Quantity != 0m
                    ? pos.UsesVariationMargin
                    : null;
        }
    }

    /// <summary>
    /// Whether <see cref="ApplyFill(string, ExecutionReport, string?, decimal, bool)"/> books a
    /// fill under daily variation margin: the report's stamp when it has one, otherwise the
    /// catalog fact <see cref="SecurityAssetClassDescriptor.SettlesDailyVariationMargin"/>.
    /// </summary>
    internal static bool ResolveVariationMargin(ExecutionReport report, bool usesFaceValuePercentageOfPar)
    {
        ArgumentNullException.ThrowIfNull(report);
        var faceValueSizing = usesFaceValuePercentageOfPar || report.UsesFaceValuePercentageOfPar;
        var descriptor = SecurityAssetClassCatalog.TryResolveLabel(report.AssetClass, out var resolved) ? resolved : null;
        return ResolveVariationMargin(report, faceValueSizing, descriptor);
    }

    private static bool ResolveVariationMargin(
        ExecutionReport report,
        bool faceValueSizing,
        SecurityAssetClassDescriptor? descriptor)
        => report.BookedVariationMargin
            ?? (!faceValueSizing && descriptor is { SettlesDailyVariationMargin: true });

    /// <summary>
    /// The money multiplier <see cref="ApplyFill(string, ExecutionReport, string?, decimal, bool)"/>
    /// books a fill at, for callers that must stamp or mirror it (the OMS stamps it on the fill
    /// increment before persisting it and carries it into the accounting event).
    /// </summary>
    internal static decimal ResolveMoneyMultiplier(
        ExecutionReport report,
        decimal contractMultiplier,
        bool usesFaceValuePercentageOfPar)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.BookedMoneyMultiplier is { } booked)
            return booked;

        var faceValueSizing = usesFaceValuePercentageOfPar || report.UsesFaceValuePercentageOfPar;
        var multiplier = report.LotMultiplier ?? contractMultiplier;
        if (multiplier <= 0m)
            throw new ArgumentOutOfRangeException(nameof(contractMultiplier), "Lot multiplier must be positive.");
        var descriptor = SecurityAssetClassCatalog.TryResolveLabel(report.AssetClass, out var resolved) ? resolved : null;
        return ResolveEconomicMultiplier(
            report, multiplier, faceValueSizing, descriptor, ResolveVariationMargin(report, faceValueSizing, descriptor));
    }

    /// <summary>
    /// The multiplier that turns a fill's quantity × quote into money in this book. Listed
    /// premium contracts — options and warrants, the classes whose catalog descriptor declares
    /// <see cref="SecurityAssetClassDescriptor.UsesOccOptionSymbols"/> — pay their premium in full,
    /// so one $2.50 option on a 100 multiplier moves $250, the same figure
    /// <c>OrderNotionalResolver</c> sizes the order at.
    /// </summary>
    /// <remarks>
    /// Face-value fills are already converted to dollars per unit of face, so they stay at 1.
    /// Futures booked under variation margin use the contract multiplier too, but only to scale
    /// the price changes they settle; no notional moves (see <c>ApplyVariationMarginFill</c>).
    /// A futures position restored from notional-model records stays at 1× until flat. Other
    /// resolved asset classes keep the 1× behaviour they had. An unresolved report that carries an option
    /// identity or a non-unit multiplier is the order-management option path: the OMS only
    /// records a multiplier above 1 from an option contract.
    /// </remarks>
    private static decimal ResolveEconomicMultiplier(
        ExecutionReport report,
        decimal multiplier,
        bool faceValueSizing,
        SecurityAssetClassDescriptor? descriptor,
        bool variationMargin)
    {
        if (faceValueSizing)
            return 1m;

        if (variationMargin)
            return multiplier;

        if (descriptor is not null)
        {
            // Read the catalog fact rather than the class name (the asset-class comparison
            // ratchet forbids spelling classes outside the catalog).
            return descriptor.UsesOccOptionSymbols ? multiplier : 1m;
        }

        return report.OptionContract is not null || multiplier != 1m ? multiplier : 1m;
    }

    /// <summary>
    /// Updates the last-known market price for <paramref name="symbol"/> across all accounts.
    /// A position opened by face-value fills stores its cost basis and market price in dollars
    /// per unit of face, so a quote still arriving as a percentage of par is normalized the
    /// same way the fill price was — otherwise a 100,000-face position marked at 102.25 would
    /// report ~$10.2M of market value instead of ~$102K.
    /// </summary>
    public void UpdateMarketPrice(string symbol, decimal price)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);

        lock (_lock)
        {
            foreach (var account in _accounts.Values)
            {
                if (account.Positions.TryGetValue(symbol, out var pos))
                    pos.MarketPrice = pos.UsesFaceValuePricing ? price / 100m : price;
            }
        }
    }

    /// <summary>Updates the last-known market price for <paramref name="symbol"/> in a specific account.</summary>
    public void UpdateMarketPrice(string accountId, string symbol, decimal price)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);

        lock (_lock)
        {
            if (_accounts.TryGetValue(accountId, out var account)
                && account.Positions.TryGetValue(symbol, out var pos))
            {
                pos.MarketPrice = pos.UsesFaceValuePricing ? price / 100m : price;
            }
        }
    }

    /// <summary>
    /// Read-only view of the double-entry ledger for this session.
    /// Returns <see langword="null"/> when no ledger was supplied at construction time.
    /// </summary>
    public IReadOnlyLedger? Ledger => _ledger;

    // ─── Corporate-action adjustment ────────────────────────────────────────

    /// <summary>
    /// Applies any corporate-action adjustments (splits, dividends) to an existing open position
    /// in the default account.  No-op when no adjuster was supplied.
    /// </summary>
    public Task ApplyCorporateActionsAsync(
        string symbol,
        DateTimeOffset positionOpenedAt,
        CancellationToken ct = default)
        => ApplyCorporateActionsAsync(_primaryAccountId, symbol, positionOpenedAt, ct);

    /// <summary>
    /// Applies corporate-action adjustments to a position in a specific <paramref name="accountId"/>.
    /// </summary>
    public async Task ApplyCorporateActionsAsync(
        string accountId,
        string symbol,
        DateTimeOffset positionOpenedAt,
        CancellationToken ct = default)
    {
        if (_corporateActionAdjuster is null || string.IsNullOrWhiteSpace(symbol))
            return;

        PaperPosition? pos;
        PaperPosition originalPosition;
        decimal originalQuantity;
        decimal originalCostBasis;
        decimal originalTotalCostBasis;
        long originalLotVersion;

        lock (_lock)
        {
            if (!_accounts.TryGetValue(accountId, out var acc)
                || !acc.Positions.TryGetValue(symbol, out pos))
            {
                return;
            }

            originalQuantity = pos.Quantity;
            originalCostBasis = pos.CostBasis;
            originalTotalCostBasis = pos.OpenCostBasis;
            originalLotVersion = pos.LotVersion;
            originalPosition = pos;
        }

        var adjustment = await _corporateActionAdjuster
            .AdjustPositionAsync(symbol, originalQuantity, originalCostBasis, originalTotalCostBasis, positionOpenedAt, ct)
            .ConfigureAwait(false);

        if (adjustment.ActionCount == 0)
            return;

        lock (_lock)
        {
            if (!_accounts.TryGetValue(accountId, out var acc)
                || !acc.Positions.TryGetValue(symbol, out pos))
            {
                return;
            }

            if (ReferenceEquals(pos, originalPosition) && pos.LotVersion == originalLotVersion
                && pos.Quantity == originalQuantity && pos.CostBasis == originalCostBasis)
            {
                var adjustedTotalBasis = adjustment.AdjustedTotalCostBasis
                    ?? Math.Abs(pos.Money(adjustment.AdjustedQuantity, adjustment.AdjustedCostBasis));
                if (_ledger is not null && Math.Abs(adjustedTotalBasis - originalTotalCostBasis) > LedgerToleranceConstants.Balance)
                    throw new InvalidOperationException(
                        "A basis-changing paper corporate action requires explicit cash and journal economics. "
                        + "The quote-only position adjuster cannot authorize a ledger posting.");
                // Rescale the lot book by the same factors so lots stay consistent with the
                // aggregate; otherwise the next lot-consuming fill falls into the shortfall
                // fallback and mis-states realized P&L (e.g. selling through a post-split
                // position priced at pre-split lot costs).
                var quantityFactor = originalQuantity == 0m
                    ? 1m
                    : adjustment.AdjustedQuantity / originalQuantity;
                // The adjuster derives its per-unit basis from the retained total, which this book
                // holds in money (quote × quantity × multiplier). Lots and CostBasis are quotes, so
                // bring that figure back to a quote first; otherwise a 100x option's lots would be
                // re-priced 100x too high and HIFO would rank them on the wrong prices.
                var adjustedUnitQuote = adjustment.AdjustedTotalCostBasis is { } adjustedTotal
                    && adjustment.AdjustedQuantity != 0m
                        ? adjustedTotal / (Math.Abs(adjustment.AdjustedQuantity) * pos.EconomicMultiplier)
                        : adjustment.AdjustedCostBasis;
                var priceFactor = originalCostBasis == 0m
                    ? 1m
                    : adjustedUnitQuote / originalCostBasis;
                pos.RescaleLots(quantityFactor, priceFactor, adjustment.AdjustedQuantity, adjustment.AdjustedTotalCostBasis);
                pos.Quantity = adjustment.AdjustedQuantity;
                pos.CostBasis = adjustment.AdjustedTotalCostBasis.HasValue && pos.Quantity != 0m
                    ? pos.OpenCostBasis / (Math.Abs(pos.Quantity) * pos.EconomicMultiplier)
                    : adjustment.AdjustedCostBasis;
                // Ownership rides on quantity, so a split that doubles the position must
                // double each fund's share too. Leaving the tallies behind would surface
                // the difference as an unattributable residual a scoped operator cannot see.
                pos.RescaleOwnerQuantities(quantityFactor);
            }
        }
    }

    // ─── Private helpers ─────────────────────────────────────────────────────

    /// <summary>
    /// Positions are keyed by SecurityId across a rename (Security Master review Priority 2 step 4):
    /// a fill whose own SecurityId matches an open holding held under an older ticker re-keys that
    /// holding to the fill's ticker instead of opening a second position. Canonical-accounting
    /// sessions recover holdings by their retained ticker, so they keep the ticker key.
    /// </summary>
    private void FollowSecurityRename(AccountState account, ExecutionReport report)
    {
        if (_canonicalAccountingRequired
            || report.SecurityId is not { } securityId || securityId == Guid.Empty
            || string.IsNullOrWhiteSpace(report.Symbol)
            || account.Positions.ContainsKey(report.Symbol))
            return;

        var renamed = account.Positions
            .Where(entry => entry.Value.SecurityId == securityId && !entry.Value.IsFlatWithoutLots)
            .Select(static entry => entry.Key)
            .ToArray();
        if (renamed.Length != 1)
            return;

        var holding = account.Positions[renamed[0]];
        account.Positions.Remove(renamed[0]);
        holding.RenameTo(report.Symbol);
        account.Positions[report.Symbol] = holding;
    }

    private void ApplyFillToAccount(
        AccountState account,
        string symbol,
        decimal signedQty,
        decimal price,
        decimal commission,
        DateTimeOffset ts,
        string orderId,
        string? ownerAccountId,
        decimal contractMultiplier,
        bool usesFaceValuePricing,
        SecurityLotUnitKind lotUnit,
        decimal economicMultiplier,
        bool variationMargin,
        FillAccountingCapture capture, Guid? canonicalFillId = null, Guid? securityId = null,
        bool strictSecurityIdentity = true)
    {
        // A report's own SecurityId must agree with the open holding. An identity taken only from
        // admission attribution (AccountingSecurityId) may be mixed across fills, so it can pin a
        // new (or flat) holding but never re-key or refuse an open one.
        if (account.Positions.TryGetValue(symbol, out var existingPosition)
            && (strictSecurityIdentity || existingPosition.SecurityId is null || existingPosition.IsFlatWithoutLots))
            existingPosition.BindSecurity(securityId);
        if (!account.Positions.TryGetValue(symbol, out var pos))
        {
            pos = new PaperPosition(symbol, price)
            {
                LotUnit = lotUnit,
                EconomicMultiplier = economicMultiplier,
                UsesVariationMargin = variationMargin,
                UsesCanonicalLotOrdering = _canonicalAccountingRequired
            };
            // Seed the exact attribution multiplier: AttributeFill only ever raises it, so a valid
            // multiplier below 1 would otherwise stay at the default and fail the equality check
            // on the very next fill.
            pos.InitializeContractMultiplier(contractMultiplier);
            pos.BindSecurity(securityId);
            account.Positions[symbol] = pos;
        }
        else if (pos.LotUnit != lotUnit)
        {
            throw new InvalidOperationException($"Fill lot denomination {lotUnit} does not match the open {pos.LotUnit} position for '{symbol}'.");
        }
        else if (pos.EconomicMultiplier != economicMultiplier || pos.UsesVariationMargin != variationMargin)
        {
            if (pos.IsFlatWithoutLots)
            {
                // Nothing is held, only fund attribution remains (for example an orphaned tally
                // after a restored legacy 1x position was closed). The new holding opens on its
                // own model; the owner tallies are kept so real offsetting exposure survives.
                pos.ResetMoneyScale(economicMultiplier, variationMargin);
            }
            else if (pos.UsesVariationMargin != variationMargin)
            {
                // A notional-model lot and a variation-margin lot settle cash differently.
                throw new InvalidOperationException(
                    $"Fill booking model (variation margin: {variationMargin}) does not match the open position (variation margin: {pos.UsesVariationMargin}) for '{symbol}'.");
            }
            else
            {
                // One book holds one money scale: blending 100x and 10x fills would misprice every lot.
                throw new InvalidOperationException($"Fill multiplier {economicMultiplier} does not match the open position's multiplier {pos.EconomicMultiplier} for '{symbol}'.");
            }
        }
        else if (pos.ContractMultiplier != contractMultiplier)
        {
            // Exposure and fund attribution read the position's single contract multiplier, so a
            // fill carrying a different one cannot be folded into the same lot book.
            throw new InvalidOperationException(
                $"Fill contract multiplier {contractMultiplier} does not match the open position multiplier {pos.ContractMultiplier} for '{symbol}'.");
        }

        if (_canonicalAccountingRequired)
        {
            pos.CanonicalOpeningLotRecordId = TradeFillAccountingIdentity.Create(_canonicalPostingScope!, canonicalFillId!.Value, "lot");
            pos.CanonicalOpeningLotLabel = $"execution:{canonicalFillId:D}";
        }

        // Once a face-value fill touches the position, its cost basis and market price are
        // held in dollars per unit of face — so later market quotes, still arriving as a
        // percentage of par, must be normalized the same way (see UpdateMarketPrice).
        if (usesFaceValuePricing)
        {
            pos.UsesFaceValuePricing = true;
        }

        // Attribution runs before the position math so it records the fill regardless of
        // which branch below applies it, and never depends on the resulting quantity.
        pos.AttributeFill(ownerAccountId, signedQty, contractMultiplier);
        if (_canonicalAccountingRequired)
        {
            pos.MarkObservedAtUtc = ts.ToUniversalTime();
            pos.MarkSource = "ExecutionFill";
        }

        // A fill that crosses through zero closes the existing side first, then opens
        // the residual on the opposite side — the residual must not be dropped.
        // Commission is charged once, on the closing leg.
        if (pos.UsesVariationMargin)
        {
            ApplyVariationMarginFill(account, pos, symbol, signedQty, price, commission, ts, capture);
        }
        else if (signedQty > 0 && pos.Quantity < 0)
        {
            var coverQty = Math.Min(signedQty, -pos.Quantity);
            ApplyCoverShort(account, pos, symbol, coverQty, price, commission, ts, capture);

            var residualQty = signedQty - coverQty;
            if (residualQty > 0m)
                ApplyBuy(account, pos, symbol, residualQty, price, 0m, ts, capture);
        }
        else if (signedQty > 0)
        {
            ApplyBuy(account, pos, symbol, signedQty, price, commission, ts, capture);
        }
        else if (signedQty < 0 && pos.Quantity > 0)
        {
            var closeQty = Math.Min(-signedQty, pos.Quantity);
            ApplySellLong(account, pos, symbol, closeQty, price, commission, ts, capture);

            var residualQty = -signedQty - closeQty;
            if (residualQty > 0m)
                ApplyShortSell(account, pos, symbol, residualQty, price, 0m, ts, capture);
        }
        else if (signedQty < 0)
        {
            ApplyShortSell(account, pos, symbol, -signedQty, price, commission, ts, capture);
        }

        if (commission > 0)
            PostCommissionEntry(account, symbol, commission, ts);

        pos.MarketPrice = price;

        // A net-flat SHARED book is not a flat book. Fund A long 100 against Fund B short
        // 100 nets to zero here, but both funds still hold real, opposing exposure that
        // gross limits must see. Only drop the position when nobody is left holding it.
        if (pos.Quantity == 0m && !pos.HasOwnerExposure)
            account.Positions.Remove(symbol);
    }

    /// <summary>
    /// Books a fill on a position that settles daily variation margin. Opening or adding moves no
    /// notional: the contracts are carried at <see cref="PaperPosition.LastSettlementPrice"/>, the
    /// quantity-weighted price at which their unsettled change starts. Reducing or closing pays or
    /// receives only the change since that price, and books it as realized P&amp;L, so the cash a
    /// round trip moves equals the sum of its settlements and its closing leg.
    /// </summary>
    private void ApplyVariationMarginFill(
        AccountState account,
        PaperPosition pos,
        string symbol,
        decimal signedQty,
        decimal price,
        decimal commission,
        DateTimeOffset ts,
        FillAccountingCapture capture)
    {
        var remaining = signedQty;

        if (pos.Quantity != 0m && Math.Sign(signedQty) != Math.Sign(pos.Quantity))
        {
            var closeQty = Math.Min(Math.Abs(signedQty), Math.Abs(pos.Quantity));
            var signedClose = Math.Sign(pos.Quantity) * closeQty;
            pos.ConsumeLots(closeQty, _lotSelectionMethod, isCoveringShort: pos.Quantity < 0m);

            var cashFlow = pos.Money(signedClose, price - pos.LastSettlementPrice);
            pos.Quantity -= signedClose;
            account.Cash += cashFlow;
            account.RealisedPnl += cashFlow;
            pos.RealisedPnl += cashFlow;
            capture.VariationMarginPnl = cashFlow;
            PostVariationMarginEntry(account, symbol, cashFlow, ts, $"Close {closeQty} {symbol} @ {price:F4} (variation margin)");

            if (pos.Quantity == 0m)
            {
                pos.CostBasis = 0m;
                pos.LastSettlementPrice = 0m;
            }

            remaining = signedQty + signedClose;
        }

        if (remaining != 0m)
        {
            var heldQty = Math.Abs(pos.Quantity);
            var addQty = Math.Abs(remaining);
            pos.LastSettlementPrice = heldQty == 0m
                ? price
                : (pos.LastSettlementPrice * heldQty + price * addQty) / (heldQty + addQty);
            pos.AddLot(remaining, price, ts);
            var newQty = pos.Quantity + remaining;
            pos.CostBasis = pos.OpenCostBasis / (Math.Abs(newQty) * pos.EconomicMultiplier);
            pos.Quantity = newQty;
        }

        account.Cash -= commission;
    }

    /// <summary>
    /// Settles the daily variation margin of an open futures position in <paramref name="accountId"/>
    /// at <paramref name="settlementPrice"/>: cash and realized P&amp;L move by
    /// (settlement − last settlement) × quantity × multiplier, and the settlement becomes the new
    /// reference price, so the position's unrealized P&amp;L returns to zero at that price. Mirrors
    /// <c>FuturePosition.SettleDaily</c>. Returns the cash moved; zero, and nothing changes, for a
    /// flat position, a notional-model position, or an account or symbol that is not held.
    /// </summary>
    public decimal ApplyVariationMarginSettlement(
        string accountId,
        string symbol,
        decimal settlementPrice,
        DateTimeOffset asOf)
    {
        if (_canonicalAccountingRequired)
            throw new InvalidOperationException("Variation-margin settlement is unsupported in canonical cash-equity accounting.");
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        if (settlementPrice <= 0m)
            throw new ArgumentOutOfRangeException(nameof(settlementPrice), "Settlement price must be positive.");

        lock (_lock)
        {
            if (!_accounts.TryGetValue(accountId, out var account)
                || !account.Positions.TryGetValue(symbol, out var pos)
                || !pos.UsesVariationMargin
                || pos.Quantity == 0m)
            {
                return 0m;
            }

            var cashFlow = pos.Money(pos.Quantity, settlementPrice - pos.LastSettlementPrice);
            account.Cash += cashFlow;
            account.RealisedPnl += cashFlow;
            pos.RealisedPnl += cashFlow;
            pos.LastSettlementPrice = settlementPrice;
            pos.MarketPrice = settlementPrice;
            PostVariationMarginEntry(account, symbol, cashFlow, asOf, $"Daily settlement {symbol} @ {settlementPrice:F4} (variation margin)");
            RetainAccountingEvidenceCutoff(asOf);
            return cashFlow;
        }
    }

    /// <summary>
    /// The open positions, in every account, that settle daily variation margin, with the price
    /// they were last settled at. An end-of-day job settles each of these once per trading day.
    /// </summary>
    public IReadOnlyList<VariationMarginPositionSnapshot> GetOpenVariationMarginPositions()
    {
        lock (_lock)
        {
            return _accounts.Values
                .SelectMany(static account => account.Positions.Values
                    .Where(static pos => pos.UsesVariationMargin && pos.Quantity != 0m)
                    .Select(pos => new VariationMarginPositionSnapshot(
                        account.AccountId, pos.Symbol, pos.Quantity, pos.LastSettlementPrice, pos.EconomicMultiplier,
                        pos.EarliestLotOpenedAt)))
                .ToArray();
        }
    }

    private void PostVariationMarginEntry(AccountState account, string symbol, decimal cashFlow, DateTimeOffset ts, string description)
    {
        if (_ledger is null || cashFlow == 0m)
            return;

        _ledger.PostLines(ts, description,
            SecurityTradePostingProjector.VariationMargin(symbol, cashFlow, LedgerScope(account), _chartOfAccounts));
    }

    private void ApplyBuy(
        AccountState account,
        PaperPosition pos,
        string symbol,
        decimal qty,
        decimal price,
        decimal commission,
        DateTimeOffset ts,
        FillAccountingCapture capture)
    {
        var notional = pos.Money(qty, price);
        pos.AddLot(qty, price, ts);
        var newQty = pos.Quantity + qty;
        pos.CostBasis = newQty == 0m ? 0m : pos.OpenCostBasis / (newQty * pos.EconomicMultiplier);
        pos.Quantity = newQty;

        var borrowed = 0m;
        if (account.MarginModel is RegTMarginModel regt)
        {
            // Reg T: the trader funds only the initial margin (50 %); the broker loans the rest.
            var cashRequired = notional * regt.LongInitialRate;
            borrowed = notional - cashRequired;
            account.Cash -= cashRequired + commission;
            pos.MarginBorrowed += borrowed;
        }
        else if (account.MarginModel is PortfolioMarginModel)
        {
            // Portfolio margin: full notional deducted from cash (stress-test margining
            // is evaluated separately via CheckMarginStatus).
            account.Cash -= notional + commission;
        }
        else
        {
            // Cash account: full notional is deducted from cash.
            account.Cash -= notional + commission;
        }

        capture.Opening = new SecurityTradePosting(
            SecurityTradePostingKind.OpenLong, qty, notional, BorrowedAmount: borrowed);
        if (_ledger is null)
            return;
        if (borrowed > 0m)
            _ledger.PostLines(ts, $"Margin borrowing — {symbol}",
                SecurityTradePostingProjector.MarginFinancing(borrowed, 0m, LedgerScope(account), _chartOfAccounts));
        // Preserve the exact financing in captured evidence, while classifying gross trade
        // cash and financing cash independently in the journal.
        PostInvestingLedgerLines(ts, $"Buy {qty} {symbol} @ {price:F4}",
            SecurityTradePostingProjector.Project(capture.Opening with { BorrowedAmount = 0m }, pos.LedgerKey, LedgerScope(account), _chartOfAccounts));
    }

    private void ApplyCoverShort(
        AccountState account,
        PaperPosition pos,
        string symbol,
        decimal qty,
        decimal price,
        decimal commission,
        DateTimeOffset ts,
        FillAccountingCapture capture)
    {
        var coverQty = Math.Min(qty, Math.Abs(pos.Quantity));
        var proceedsRemoved = pos.ConsumeLots(coverQty, _lotSelectionMethod, isCoveringShort: true);
        var coverCost = pos.Money(coverQty, price);
        var realised = proceedsRemoved - coverCost;

        // Release proportional short margin collateral back to cash.
        var marginReleased = 0m;
        if (pos.MarginBorrowed < 0m && pos.Quantity < 0m)
        {
            var closingRatio = coverQty / Math.Abs(pos.Quantity);
            marginReleased = Math.Abs(pos.MarginBorrowed) * closingRatio;
            pos.MarginBorrowed += marginReleased; // reduce the held collateral (stored as negative)
        }

        pos.Quantity += coverQty;
        pos.CostBasis = pos.Quantity == 0m ? 0m : pos.OpenCostBasis / (Math.Abs(pos.Quantity) * pos.EconomicMultiplier);

        // Cash: buy-to-cover cost minus the extra margin collateral released.
        account.Cash -= coverCost + commission;
        account.Cash += marginReleased;
        account.RealisedPnl += realised;
        pos.RealisedPnl += realised;

        capture.Closing = new SecurityTradePosting(
            SecurityTradePostingKind.CoverShort, coverQty, coverCost, proceedsRemoved);
        capture.ShortCollateralReleased = marginReleased;
        if (_ledger is not null)
        {
            PostInvestingLedgerLines(ts, $"Cover {coverQty} {symbol} @ {price:F4}",
                SecurityTradePostingProjector.Project(capture.Closing, pos.LedgerKey, LedgerScope(account), _chartOfAccounts));
            if (marginReleased > 0m)
                _ledger.PostLines(ts, $"Reg T short collateral released {coverQty} {symbol}",
                    SecurityTradePostingProjector.ShortCollateral(marginReleased, true, LedgerScope(account), _chartOfAccounts));
        }
    }

    private void ApplySellLong(
        AccountState account,
        PaperPosition pos,
        string symbol,
        decimal qty,
        decimal price,
        decimal commission,
        DateTimeOffset ts,
        FillAccountingCapture capture)
    {
        var closeQty = Math.Min(qty, pos.Quantity);
        var costBasisRemoved = pos.ConsumeLots(closeQty, _lotSelectionMethod, isCoveringShort: false);
        var proceeds = pos.Money(closeQty, price);
        var realised = proceeds - costBasisRemoved;

        // For margin positions, proportionally repay the broker loan before crediting cash.
        var loanRepaid = 0m;
        if (pos.MarginBorrowed > 0m && pos.Quantity > 0m)
        {
            var closingRatio = closeQty / pos.Quantity;
            loanRepaid = pos.MarginBorrowed * closingRatio;
            pos.MarginBorrowed -= loanRepaid;
        }

        pos.Quantity -= closeQty;
        pos.CostBasis = pos.Quantity == 0m ? 0m : pos.OpenCostBasis / (Math.Abs(pos.Quantity) * pos.EconomicMultiplier);

        // The trader receives proceeds minus the loan repayment.
        account.Cash += proceeds - loanRepaid - commission;
        account.RealisedPnl += realised;
        pos.RealisedPnl += realised;

        capture.Closing = new SecurityTradePosting(
            SecurityTradePostingKind.CloseLong, closeQty, proceeds, costBasisRemoved, LoanRepaid: loanRepaid);
        if (_ledger is null)
            return;
        PostInvestingLedgerLines(ts, $"Sell {closeQty} {symbol} @ {price:F4}",
            SecurityTradePostingProjector.Project(capture.Closing with { LoanRepaid = 0m }, pos.LedgerKey, LedgerScope(account), _chartOfAccounts));
        if (loanRepaid > 0m)
            _ledger.PostLines(ts, $"Margin repayment — {symbol}",
                SecurityTradePostingProjector.MarginFinancing(0m, loanRepaid, LedgerScope(account), _chartOfAccounts));
    }

    private void ApplyShortSell(
        AccountState account,
        PaperPosition pos,
        string symbol,
        decimal qty,
        decimal price,
        decimal commission,
        DateTimeOffset ts,
        FillAccountingCapture capture)
    {
        var proceeds = pos.Money(qty, price);
        pos.AddLot(-qty, price, ts);
        var newQty = pos.Quantity - qty;
        pos.CostBasis = newQty == 0m
            ? 0m
            : pos.OpenCostBasis / (Math.Abs(newQty) * pos.EconomicMultiplier);
        pos.Quantity = newQty;

        var collateralHeld = 0m;
        if (account.MarginModel is RegTMarginModel regt)
        {
            // Reg T: broker retains the short proceeds; trader must post the additional
            // margin (ShortInitialRate - 1) × notional on top.
            // e.g. 150 % total collateral: broker keeps 100 % proceeds + trader posts 50 %.
            var additionalMargin = proceeds * (regt.ShortInitialRate - 1m);
            account.Cash -= additionalMargin + commission;

            // Track total collateral held as a negative MarginBorrowed (broker holds it).
            collateralHeld = proceeds * regt.ShortInitialRate;
            pos.MarginBorrowed -= collateralHeld;
        }
        else
        {
            // Cash account: proceeds credited immediately; short position is funded by proceeds.
            account.Cash += proceeds - commission;
        }

        capture.Opening = new SecurityTradePosting(SecurityTradePostingKind.OpenShort, qty, proceeds);
        capture.ShortCollateralHeld = collateralHeld;
        if (_ledger is null)
            return;
        PostInvestingLedgerLines(ts, $"Short sell {qty} {symbol} @ {price:F4}",
            SecurityTradePostingProjector.Project(capture.Opening, pos.LedgerKey, LedgerScope(account), _chartOfAccounts));

        // Collateral held by the broker is an asset, but is not available cash.
        if (collateralHeld > 0m)
            _ledger?.PostLines(ts, $"Reg T short collateral {qty} {symbol}",
                SecurityTradePostingProjector.ShortCollateral(collateralHeld, false, LedgerScope(account), _chartOfAccounts));
    }


}

internal sealed record PaperFillAccountingResult(
    TradeFillAccountingEvidence? Evidence,
    decimal RealizedPnl,
    decimal NewCash)
{
    public IReadOnlyList<Meridian.Contracts.Operations.MarketDataInputEvidence>? MarketDataEvidence { get; init; }
}

// ─── Supporting types ───────────────────────────────────────────────────────

/// <summary>
/// An open position that settles daily variation margin, as an end-of-day settlement job sees it.
/// </summary>
/// <param name="AccountId">The account holding the position.</param>
/// <param name="Symbol">The futures symbol.</param>
/// <param name="Quantity">Signed contracts held (negative for shorts).</param>
/// <param name="LastSettlementPrice">The per-unit price the unsettled change is measured from.</param>
/// <param name="ContractMultiplier">The multiplier that scales each price change into money.</param>
/// <param name="OpenedAt">When the oldest open lot was opened; no day closing before it needs settling.</param>
public sealed record VariationMarginPositionSnapshot(
    string AccountId,
    string Symbol,
    decimal Quantity,
    decimal LastSettlementPrice,
    decimal ContractMultiplier,
    DateTimeOffset? OpenedAt);

/// <summary>
/// Defines one account within a multi-account paper trading session.
/// </summary>
/// <param name="AccountId">Unique account identifier.</param>
/// <param name="DisplayName">Human-readable name.</param>
/// <param name="Kind">Brokerage or Bank.</param>
/// <param name="InitialCash">Opening cash balance.</param>
/// <param name="MarginType">
///   Margin regime for this account.
///   Defaults to <see cref="MarginAccountType.Cash"/> (no borrowing).
/// </param>
/// <param name="MarginModel">
///   Optional explicit margin model. When <see langword="null"/> a default model is
///   created automatically for <see cref="MarginAccountType.RegT"/> and
///   <see cref="MarginAccountType.PortfolioMargin"/> accounts.
/// </param>
public sealed record AccountDefinition(
    string AccountId,
    string DisplayName,
    AccountKind Kind,
    decimal InitialCash,
    MarginAccountType MarginType = MarginAccountType.Cash,
    IMarginModel? MarginModel = null);

/// <summary>
/// Mutable per-account state maintained by <see cref="PaperTradingPortfolio"/>.
/// Also implements <see cref="IAccountPortfolio"/> for the read-only public surface.
/// </summary>
/// <summary>
/// Mutable per-account state maintained by <see cref="PaperTradingPortfolio"/>.
/// Also implements <see cref="IAccountPortfolio"/> for the read-only public surface.
/// </summary>
internal sealed class AccountState : IAccountPortfolio
{
    public string AccountId { get; }
    public string DisplayName { get; }
    public AccountKind Kind { get; }
    public decimal Cash { get; set; }
    public decimal RealisedPnl { get; set; }
    public MarginAccountType MarginType { get; }

    /// <summary>Active margin model; <see langword="null"/> for cash accounts.</summary>
    public IMarginModel? MarginModel { get; }

    public Dictionary<string, PaperPosition> Positions { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The owning portfolio's lock. Read-only projections off this account enumerate the
    /// live position dictionary, and a fill mutating it mid-enumeration throws. Since the
    /// pre-trade risk gate reads these projections on every submission, that exception
    /// surfaces as a server error refusing live order flow.
    /// </summary>
    private readonly Lock _syncRoot;

    public AccountState(
        string accountId,
        string displayName,
        AccountKind kind,
        decimal cash,
        MarginAccountType marginType = MarginAccountType.Cash,
        IMarginModel? marginModel = null,
        Lock? syncRoot = null)
    {
        _syncRoot = syncRoot ?? new Lock();
        AccountId = accountId;
        DisplayName = displayName;
        Kind = kind;
        Cash = cash;
        MarginType = marginType;
        MarginModel = marginModel ?? marginType switch
        {
            MarginAccountType.RegT => new RegTMarginModel(),
            MarginAccountType.PortfolioMargin => new PortfolioMarginModel(),
            _ => null,
        };
    }

    // IAccountPortfolio explicit implementation (read-only projection)
    IReadOnlyDictionary<string, IPosition> IAccountPortfolio.Positions
    {
        get
        {
            lock (_syncRoot)
            {
                return Positions.ToDictionary(
                    static kv => kv.Key,
                    static kv => (IPosition)kv.Value.ToExecutionPosition(),
                    StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    /// <summary>
    /// Total amount borrowed from the broker to fund long positions.
    /// Zero for cash accounts and for accounts with no margin longs.
    /// </summary>
    public decimal MarginBalance => Positions.Values
        .Where(static p => p.MarginBorrowed > 0m)
        .Sum(static p => p.MarginBorrowed);

    /// <summary>
    /// Total collateral held by the broker against short positions.
    /// Zero for cash accounts and accounts with no open shorts.
    /// </summary>
    public decimal ShortMarginCollateral => Positions.Values
        .Where(static p => p.MarginBorrowed < 0m)
        .Sum(static p => Math.Abs(p.MarginBorrowed));

    public decimal UnrealisedPnl => Positions.Values.Sum(static p => p.UnrealisedPnl);

    public decimal LongMarketValue => Positions.Values
        .Where(static p => p.Quantity > 0)
        .Sum(static p => p.MarketValue);

    public decimal ShortMarketValue => Positions.Values
        .Where(static p => p.Quantity < 0)
        .Sum(static p => p.MarketValue);

    /// <summary>
    /// Available buying power based on the margin regime.
    /// <list type="bullet">
    ///   <item>Cash account: equals <see cref="Cash"/>.</item>
    ///   <item>Reg T: up to 2× cash equity (50 % initial margin rate).</item>
    ///   <item>Portfolio margin: model-specific; defaults to <see cref="Cash"/>.</item>
    /// </list>
    /// </summary>
    public decimal BuyingPower =>
        MarginModel is RegTMarginModel regt && regt.LongInitialRate > 0m
            ? Cash / regt.LongInitialRate
            : Cash;

    public ExecutionAccountDetailSnapshot TakeSnapshot()
    {
        var positionList = Positions.Values
            .Select(static p => p.ToExecutionPosition())
            .ToArray();

        var longMv = LongMarketValue;
        var shortMv = ShortMarketValue;

        return new ExecutionAccountDetailSnapshot(
            AccountId: AccountId,
            DisplayName: DisplayName,
            Kind: Kind,
            Cash: Cash,
            MarginBalance: MarginBalance,
            LongMarketValue: longMv,
            ShortMarketValue: shortMv,
            GrossExposure: longMv + shortMv,
            NetExposure: longMv - shortMv,
            UnrealisedPnl: UnrealisedPnl,
            RealisedPnl: RealisedPnl,
            Positions: positionList,
            AsOf: DateTimeOffset.UtcNow,
            MarginType: MarginType,
            BuyingPower: BuyingPower,
            ShortMarginCollateral: ShortMarginCollateral);
    }
}
