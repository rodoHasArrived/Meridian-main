using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Optimization;
using Meridian.Optimization.CashFlowMatching;

namespace Meridian.Instruments.FixedIncome;

/// <summary>
/// Liability-driven dedicated funding proposal for one account and currency. Existing receipts come from
/// the account's accepted bond holdings through <see cref="IBondPortfolioRiskService"/> and the shared bond
/// model; candidate cash flows and purchase costs come from the same bond model for Security Master
/// bonds; the minimum-new-money purchase set is solved by the governed <see cref="CashFlowMatchingOptimizer"/>
/// and re-verified as a decimal cash ledger. Read-only: it writes no holdings, journals or orders.
/// </summary>
public sealed class AssetLiabilityDedicationService(IBondPortfolioRiskService risk, IBondWorkflowService bonds,
    OptimizationEngine engine, IBondReferenceService? references = null, TimeProvider? clock = null) : IAssetLiabilityDedicationService
{
    public const string MethodologyVersion = "alm-dedication-v1";
    public const int MaxCandidates = 200;
    private const decimal UnitFace = 100m;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<AssetLiabilityDedicationResult> ProposeAsync(AccountCashForecastScopeDto scope,
        AssetLiabilityDedicationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(request);
        var now = _clock.GetUtcNow();
        Validate(request, now);
        var start = request.Context.SettlementDate!.Value;
        var currency = request.Currency;
        var profile = request.Liabilities;
        var issues = new List<string>();
        var limitations = new List<string>
        {
            "The proposal is a hypothetical analysis. It carries no order authority and changes no holdings, journals or mandates.",
            "Purchases are assumed to settle on the analysis start at the stated or model-selected price, in the face proposed, with no market impact.",
            "Surplus cash earns no reinvestment income; contractual receipts are not assumed to be reinvested.",
            "New money not invested in bonds is held as cash from the start. Without a new money limit every shortfall can be funded, so cost and concentration limits change the mix rather than feasibility.",
            "Each liability must be met on its payment date from cash on hand that day; end-of-day netting applies and intraday order is unknown.",
            "Candidates with embedded exercise rights or projected floating receipts are excluded: their receipts are not contractual certainties.",
            "Receipts dated after the last liability in scope are not credited.",
            "The proposal covers only liabilities in the request currency. Other currencies are neither converted nor funded.",
            "Credit default, downgrade and liquidity risk of the proposed bonds are not modeled.",
        };
        var assumptions = new List<string>(profile.Assumptions.Select(a => $"Liability profile: {a}"));

        var contentHash = AssetLiabilityEngine.ProfileContentSha256(profile);
        var flowsInCurrency = profile.Flows.Where(f => f.Currency == currency).ToArray();
        var otherCurrencies = profile.Flows.Where(f => f.Currency != currency).Select(f => f.Currency).Distinct(StringComparer.Ordinal).Order().ToArray();
        if (otherCurrencies.Length > 0)
            issues.Add($"Liabilities in {string.Join(", ", otherCurrencies)} are outside this {currency} proposal and are not funded by it.");
        var beyond = flowsInCurrency.Count(f => f.PaymentDate > request.HorizonEnd);
        if (beyond > 0)
            issues.Add($"{beyond} {currency} liability flow(s) after the horizon end are outside the proposal.");
        var inScope = flowsInCurrency.Where(f => f.PaymentDate <= request.HorizonEnd).ToArray();
        var overdue = inScope.Count(f => f.PaymentDate < start);
        if (overdue > 0)
            issues.Add($"{overdue} {currency} liability flow(s) dated before the analysis start are treated as payable on the start date; confirm whether they were settled.");
        if (inScope.Any(f => f.Basis == AlmLiabilityBasis.Projected))
            limitations.Add("Some liability amounts are projected under the profile's stated assumptions; they are not confirmed obligations.");

        var openings = request.OpeningLiquidity.Where(o => o.Currency == currency).ToArray();
        decimal? openingCash = openings.Length == 1 ? openings[0].Amount : null;
        var reserve = openings.Length == 1 ? openings[0].MinimumReserve : 0m;
        if (openings.Length == 0)
            issues.Add($"No settled {currency} opening cash was supplied. Supply 0 when none is held.");
        else if (openings.Length > 1)
            issues.Add($"More than one {currency} opening cash row was supplied.");

        AssetLiabilityDedicationResult Result(AlmDedicationStatus status, IReadOnlyList<AlmDedicationLedgerRowDto> current,
            Guid? batch, string? holdingsHash, IReadOnlyList<AlmDedicationCandidateEvaluationDto> candidates,
            IReadOnlyList<string> diagnostics, decimal? newMoney = null, decimal? totalCost = null,
            IReadOnlyList<AlmDedicationPurchaseDto>? purchases = null, IReadOnlyList<AlmDedicationLedgerRowDto>? proposed = null,
            AlmDedicationSolverDto? solver = null)
        {
            var firstShortfall = current.FirstOrDefault(r => r.Shortfall > 0m);
            return new(RunId(request), MethodologyVersion, scope, request.Context, currency, start, request.HorizonEnd, batch, holdingsHash,
                profile.ProfileId, profile.Version, contentHash, status, openingCash, reserve, newMoney, totalCost, purchases ?? [], candidates,
                current, firstShortfall?.Date, current.Count == 0 ? null : current.Max(r => r.Shortfall), proposed ?? [], solver, diagnostics,
                assumptions, limitations, issues, now);
        }

        var missing = inScope.Where(f => f.Amount is null).Select(f => f.FlowId).ToArray();
        if (missing.Length > 0)
            issues.Add($"Liability flow(s) {string.Join(", ", missing)} have no amount. An unavailable obligation is not treated as zero, so funding cannot be established.");
        if (inScope.Length == 0)
            issues.Add($"The profile has no {currency} liabilities within the horizon.");
        if (missing.Length > 0 || inScope.Length == 0 || openingCash is null)
            return Result(AlmDedicationStatus.Unavailable, [], null, null, [], []);

        // Existing receipts from the accepted holdings population, at their contractual and forecast amounts.
        var existing = new Dictionary<DateOnly, decimal>();
        Guid? batchId = null;
        string? holdingsHash = null;
        if (request.IncludeExistingHoldings)
        {
            var portfolio = await risk.CalculateAsync(scope, new BondPortfolioRiskRequest(request.Context, 100m, 0m), ct).ConfigureAwait(false);
            batchId = portfolio.HoldingsBatchId;
            holdingsHash = portfolio.HoldingsContentHash;
            if (portfolio.HoldingsBatchId is null || portfolio.Issues.Count > 0)
            {
                issues.Add("The accepted holdings population is unavailable or contains exclusions, so existing receipts are unknown. Exclude existing holdings explicitly to dedicate from cash alone.");
                issues.AddRange(portfolio.Issues);
                return Result(AlmDedicationStatus.Unavailable, [], batchId, holdingsHash, [], []);
            }
            foreach (var position in portfolio.Positions.Where(p => p.Currency == currency))
            {
                ct.ThrowIfCancellationRequested();
                var model = position is { HoldingTermsConflict: false, CalculationRequest: { } calculation }
                    ? await bonds.CalculateAsync(calculation, ct).ConfigureAwait(false) : null;
                if (model is null || model.IsBlocked)
                {
                    issues.Add($"Security {position.SecurityId}: scheduled receipts of an existing holding are unavailable, so funding cannot be established.");
                    return Result(AlmDedicationStatus.Unavailable, [], batchId, holdingsHash, [], []);
                }
                var sign = Math.Sign(position.SignedOriginalFace);
                foreach (var flow in model.CashFlows.Where(f => f.PaymentDate > start && f.PaymentDate <= request.HorizonEnd))
                    existing[flow.PaymentDate] = existing.GetValueOrDefault(flow.PaymentDate) + sign * flow.Total;
                if (model.ExerciseScenarios.Count > 0)
                    limitations.Add($"Existing holding {position.SecurityId} has exercise rights; its receipts are scheduled to final maturity and an exercise would change them.");
                if (model.CashFlows.Any(f => f.IsForecast))
                    limitations.Add($"Existing holding {position.SecurityId} relies on projected floating receipts, which are not contractual.");
            }
        }
        else
            limitations.Add("Existing holdings were excluded at the request; their receipts are not credited.");

        var payments = inScope.GroupBy(f => f.PaymentDate < start ? start : f.PaymentDate)
            .ToDictionary(g => g.Key, g => g.Sum(f => f.Amount!.Value));
        var current = CurrentLedger(start, openingCash.Value, reserve, existing, payments);

        // Candidate evidence from the shared bond model.
        var lastLiability = payments.Keys.Max();
        var evaluations = new List<AlmDedicationCandidateEvaluationDto>();
        var instruments = new List<(MatchingInstrument Instrument, string? Issuer)>();
        foreach (var candidate in request.Candidates)
        {
            ct.ThrowIfCancellationRequested();
            var reference = references is null ? null : await references.GetReferenceAsOfAsync(candidate.SecurityId, start, ct).ConfigureAwait(false);
            var issuer = reference?.IssuerName;
            var model = await bonds.CalculateAsync(new BondWorkflowRequest(candidate.SecurityId, request.Context, UnitFace,
                candidate.CleanPricePer100, start), ct).ConfigureAwait(false);
            var priceSource = candidate.CleanPricePer100 is { } stated
                ? $"Stated clean price {stated} per 100"
                : model?.QuoteObservationId is { } quote ? $"Retained quote {quote}" : "Model price selection";
            var flows = model?.CashFlows.Where(f => f.PaymentDate > start).ToArray() ?? [];
            var cost = model?.TotalCash ?? model?.DirtyConsideration;
            string? reason = model switch
            {
                null => "The security has no bond model.",
                { IsBlocked: true } => "The bond model is blocked: " + string.Join(" ", model.Issues.Where(i => i.BlocksCalculation).Select(i => i.Reason)),
                _ when model.Currency != currency => $"Denominated in {model.Currency}, not {currency}; no conversion is assumed.",
                _ when model.ExerciseScenarios.Count > 0 => "Embedded exercise rights make its receipts contingent.",
                _ when flows.Any(f => f.IsForecast) => "Its receipts are projected from index or forward curves, not contractual.",
                _ when cost is not > 0m => "No purchase price is available.",
                _ when !flows.Any(f => f.PaymentDate <= lastLiability && f.Total > 0m) => "It pays nothing on or before the last liability.",
                _ when request.MaxIssuerCostShare is not null && string.IsNullOrWhiteSpace(issuer) => "Its issuer is unknown, so the issuer limit cannot be applied.",
                _ => null
            };
            evaluations.Add(new(candidate.SecurityId, issuer, flows.Length == 0 ? null : flows.Max(f => f.PaymentDate), cost, priceSource,
                reason is null, reason));
            if (reason is not null)
                continue;
            var perUnit = flows.GroupBy(f => f.PaymentDate).ToDictionary(g => g.Key, g => g.Sum(f => f.Total));
            instruments.Add((new MatchingInstrument(candidate.SecurityId.ToString("D"), currency, cost!.Value, perUnit,
                candidate.MaxFace is { } maxFace ? maxFace / UnitFace : null, (request.LotFace ?? UnitFace) / UnitFace), issuer));
        }

        if (current.All(r => r.Shortfall == 0m))
            return Result(AlmDedicationStatus.AlreadyFunded, current, batchId, holdingsHash, evaluations,
                ["Existing receipts and opening cash meet every payment with the reserve kept. No purchase is proposed."], 0m, 0m);
        if (instruments.Count == 0)
        {
            // Cash held from the start is the only funding route; it earns nothing, so the requirement is the
            // largest reserve shortfall on the current ledger.
            var cashOnly = current.Max(r => r.Shortfall);
            var structural = StructuralDiagnostics(current, []).Append("No candidate is eligible; only new money held as cash can fund the shortfall.").ToArray();
            if (request.MaxNewMoney is { } cap && cashOnly > cap)
                return Result(AlmDedicationStatus.Infeasible, current, batchId, holdingsHash, evaluations,
                    [.. structural, $"Holding cash needs {cashOnly:0.##} {currency} of new money, above the {cap} {currency} limit. No limit was relaxed."]);
            var funded = current.Select(r => r with
            {
                NewMoney = r.Date == start ? cashOnly : 0m,
                ClosingCash = r.ClosingCash + cashOnly,
                Shortfall = r.ClosingCash + cashOnly < reserve ? reserve - r.ClosingCash - cashOnly : 0m
            }).ToArray();
            return Result(AlmDedicationStatus.Proposed, current, batchId, holdingsHash, evaluations,
                [.. structural, $"Minimum new money {cashOnly:0.##} {currency} at {start:yyyy-MM-dd}, held as cash."], cashOnly, 0m, [], funded);
        }

        var matching = new CashFlowMatchingRequest(currency, instruments.Select(i => i.Instrument).ToArray(),
            payments.Select(p => new MatchingLiability(p.Key, p.Value)).ToArray(), InitialCash: openingCash.Value,
            RequireWholeLots: request.LotFace is not null)
        {
            PurchaseDate = start,
            CommittedFlows = existing.Where(e => e.Key <= lastLiability).ToDictionary(e => e.Key, e => e.Value),
            MinimumSurplus = reserve,
            MaxTotalCost = request.MaxPurchaseCost,
            MaxNewMoney = request.MaxNewMoney,
            CostShareLimits = ShareLimits(request, instruments)
        };
        var solved = new CashFlowMatchingOptimizer(engine).Optimize(matching, cancellationToken: ct);
        assumptions.AddRange(solved.Assumptions);
        var solver = new AlmDedicationSolverDto(solved.Optimization.Solver?.Name ?? "unavailable",
            solved.Optimization.Solver?.RuntimeVersion ?? "unavailable", solved.Status.ToString());
        if (solved.Status == OptimizationStatus.Cancelled)
            throw new OperationCanceledException(ct);
        if (!solved.IsUsable)
        {
            var diagnostics = new List<string>(StructuralDiagnostics(current, instruments.Select(i => i.Instrument).ToArray()));
            if (solved.Status == OptimizationStatus.Infeasible)
            {
                diagnostics.Add("The stated limits cannot all hold. No proposal is published and no limit was relaxed.");
                diagnostics.AddRange(LimitDiagnostics(matching, ct));
                return Result(AlmDedicationStatus.Infeasible, current, batchId, holdingsHash, evaluations, diagnostics, solver: solver);
            }
            issues.Add($"The optimizer returned {solved.Status}: {string.Join(" ", solved.Diagnostics)}");
            return Result(AlmDedicationStatus.Unavailable, current, batchId, holdingsHash, evaluations, diagnostics, solver: solver);
        }

        var issuers = instruments.ToDictionary(i => i.Instrument.InstrumentId, i => i.Issuer, StringComparer.Ordinal);
        var total = solved.TotalCost!.Value;
        var purchases = solved.Holdings!.Where(h => h.Units > 0m)
            .Select(h => new AlmDedicationPurchaseDto(Guid.Parse(h.InstrumentId), issuers[h.InstrumentId], h.Units * UnitFace, h.Cost,
                total == 0m ? 0m : h.Cost / total))
            .OrderByDescending(p => p.Cost).ThenBy(p => p.SecurityId).ToArray();
        var proposed = solved.Coverage!.Select(r => new AlmDedicationLedgerRowDto(r.Date, r.Liability, r.CommittedFlows, r.InstrumentInflows,
            r.PurchaseCost, r.NewMoney, r.SurplusOut, r.Shortfall)).ToArray();
        return Result(AlmDedicationStatus.Proposed, current, batchId, holdingsHash, evaluations,
            [$"Minimum new money {solved.NewMoney:0.##} {currency} at {start:yyyy-MM-dd}; verified on a decimal cash ledger."],
            solved.NewMoney, total, purchases, proposed, solver);
    }

    /// <summary>
    /// Cumulative end-of-day cash from opening settled cash, existing receipts and liability payments.
    /// Deficits are carried, not floored, so a later receipt cannot hide an earlier shortfall.
    /// </summary>
    public static IReadOnlyList<AlmDedicationLedgerRowDto> CurrentLedger(DateOnly start, decimal openingCash, decimal reserve,
        IReadOnlyDictionary<DateOnly, decimal> receipts, IReadOnlyDictionary<DateOnly, decimal> payments)
    {
        var rows = new List<AlmDedicationLedgerRowDto>();
        var cash = openingCash;
        foreach (var date in receipts.Keys.Concat(payments.Keys).Append(start).Distinct().Order())
        {
            var received = receipts.GetValueOrDefault(date);
            var paid = payments.GetValueOrDefault(date);
            cash += received - paid;
            rows.Add(new(date, paid, received, 0m, 0m, 0m, cash, cash < reserve ? reserve - cash : 0m));
        }
        return rows;
    }

    private static IReadOnlyList<MatchingCostShareLimit> ShareLimits(AssetLiabilityDedicationRequest request,
        IReadOnlyList<(MatchingInstrument Instrument, string? Issuer)> instruments)
    {
        var limits = new List<MatchingCostShareLimit>();
        if (request.MaxIssuerCostShare is { } issuerShare)
            limits.AddRange(instruments.GroupBy(i => i.Issuer!.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(g => new MatchingCostShareLimit($"issuer:{g.Key}", g.Select(i => i.Instrument.InstrumentId).ToArray(), issuerShare)));
        if (request.MaxSecurityCostShare is { } securityShare)
            limits.AddRange(instruments.Select(i => new MatchingCostShareLimit($"security:{i.Instrument.InstrumentId}",
                [i.Instrument.InstrumentId], securityShare)));
        return limits;
    }

    /// <summary>
    /// Shortfall dates no eligible candidate can reach: nothing pays on or before them, so only new money
    /// held as cash could meet them, and the proposal does not assume that.
    /// </summary>
    private static IEnumerable<string> StructuralDiagnostics(IReadOnlyList<AlmDedicationLedgerRowDto> current,
        IReadOnlyList<MatchingInstrument> instruments)
    {
        var earliest = instruments.SelectMany(i => i.CashFlowPerUnit.Keys).DefaultIfEmpty(DateOnly.MaxValue).Min();
        var first = current.FirstOrDefault(r => r.Shortfall > 0m);
        if (first is not null && first.Date < earliest)
            yield return earliest == DateOnly.MaxValue
                ? $"First shortfall: {first.Shortfall:0.##} on {first.Date:yyyy-MM-dd}."
                : $"First shortfall: {first.Shortfall:0.##} on {first.Date:yyyy-MM-dd}, before the earliest eligible candidate receipt on {earliest:yyyy-MM-dd}. New money held as cash would be needed for it.";
    }

    /// <summary>
    /// Identifies which stated limits block feasibility by solving without each group in turn. These
    /// solves are diagnostics only: their purchases are never reported or proposed.
    /// </summary>
    private IEnumerable<string> LimitDiagnostics(CashFlowMatchingRequest matching, CancellationToken ct)
    {
        CashFlowMatchingResult Solve(CashFlowMatchingRequest variant) => new CashFlowMatchingOptimizer(engine).Optimize(variant, cancellationToken: ct);
        var unlimited = Solve(matching with { MaxNewMoney = null, MaxTotalCost = null, CostShareLimits = null });
        if (unlimited.IsUsable && matching.MaxNewMoney is { } cap)
            yield return $"Without any limit the minimum new money is {unlimited.NewMoney:0.##} {matching.Currency}, against {cap} {matching.Currency} available.";
        if (matching.MaxNewMoney is null)
            yield break;
        if (matching.MaxTotalCost is not null && Solve(matching with { MaxTotalCost = null }).IsUsable)
            yield return $"The purchase cost ceiling of {matching.MaxTotalCost} {matching.Currency} blocks funding; the other limits could hold without it.";
        if (matching.CostShareLimits is { Count: > 0 } && Solve(matching with { CostShareLimits = null }).IsUsable)
            yield return "The issuer or security concentration limits block funding; the other limits could hold without them.";
        if (!Solve(matching with { MaxTotalCost = null, CostShareLimits = null }).IsUsable)
            yield return "Even without the cost ceiling and concentration limits, the available new money cannot meet every payment with the reserve kept.";
    }

    private static string RunId(AssetLiabilityDedicationRequest request) =>
        string.IsNullOrWhiteSpace(request.RunId) ? Guid.NewGuid().ToString("D") : request.RunId.Trim();

    private static void Validate(AssetLiabilityDedicationRequest request, DateTimeOffset now)
    {
        if (request.Context is null || request.Context.SettlementDate is not { } start || request.Context.KnownAt is not { } knownAt
            || request.Context.AsOf == default || request.Context.AsOf.Offset != TimeSpan.Zero || knownAt.Offset != TimeSpan.Zero
            || knownAt > now || request.Context.AsOf > now)
            throw new ArgumentException("Explicit UTC economic, settlement and knowledge cutoffs that are not in the future are required.", nameof(request));
        if (request.HorizonEnd < start || request.HorizonEnd.DayNumber - start.DayNumber > 366 * 50)
            throw new ArgumentException("The horizon must end on or after the analysis start and within 50 years.", nameof(request));
        if (request.Currency is not { Length: 3 } || !request.Currency.All(char.IsAsciiLetterUpper))
            throw new ArgumentException("An ISO currency code is required.", nameof(request));
        var profileErrors = AssetLiabilityEngine.ValidateProfile(request.Liabilities);
        if (profileErrors.Count > 0)
            throw new ArgumentException(string.Join(" ", profileErrors), nameof(request));
        if (request.OpeningLiquidity is null || request.OpeningLiquidity.Any(o => o is null || o.Currency is not { Length: 3 }
                || string.IsNullOrWhiteSpace(o.Source) || o.MinimumReserve < 0m || o.Amount < 0m))
            throw new ArgumentException("Opening cash rows need a currency, a source and non-negative amounts and reserves.", nameof(request));
        if (request.Candidates is null || request.Candidates.Count > MaxCandidates || request.Candidates.Any(c => c is null
                || c.SecurityId == Guid.Empty || c.CleanPricePer100 is <= 0m || c.MaxFace is < 0m)
            || request.Candidates.GroupBy(c => c.SecurityId).Any(g => g.Count() > 1))
            throw new ArgumentException($"Up to {MaxCandidates} distinct candidates with positive prices and non-negative face limits are supported.", nameof(request));
        if (request.MaxPurchaseCost is < 0m || request.MaxNewMoney is < 0m || request.MaxIssuerCostShare is <= 0m or > 1m || request.MaxSecurityCostShare is <= 0m or > 1m
            || request.LotFace is <= 0m)
            throw new ArgumentException("The cost ceiling must be non-negative, concentration limits above 0 and at most 1, and the lot face positive.", nameof(request));
    }
}
