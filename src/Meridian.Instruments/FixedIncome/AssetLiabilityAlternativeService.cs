using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Instruments.FixedIncome;

/// <summary>
/// Evaluates declared asset-side alternatives (trades, new money, assumed exercises) against the liabilities of one
/// retained run. Every alternative is the retained asset population with the declared changes, passed through the same
/// <see cref="AssetLiabilityEngine"/>. The base must first reproduce exactly from its own retained inputs, so a
/// difference can only come from the declared changes. Read-only: it writes no holdings, journals or orders.
/// </summary>
public sealed class AssetLiabilityAlternativeService(IBondWorkflowService bonds, ISecurityCurveStore? curves = null,
    TimeProvider? clock = null) : IAssetLiabilityAlternativeService
{
    public const string MethodologyVersion = "alm-alternatives-v3";
    public const int MaxAlternatives = 10;
    public const int MaxTrades = 50;

    /// <summary>Largest difference, in money, accepted between retained and re-read receipts of one holding on one date.</summary>
    private const decimal ReceiptTolerance = 0.005m;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<AssetLiabilityAlternativesResult> EvaluateAsync(AccountCashForecastScopeDto scope,
        AssetLiabilityAnalysisSnapshotDto baseRun, AssetLiabilityAlternativesRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(baseRun);
        ArgumentNullException.ThrowIfNull(request);
        var retained = baseRun.Result;
        if (retained.Scope != scope || !string.Equals(retained.RunId, request.BaseRunId, StringComparison.Ordinal))
            throw new ArgumentException("The base run belongs to another account or run identity.", nameof(baseRun));
        Validate(request, retained);

        var inputs = await RebuildInputsAsync(baseRun, ct).ConfigureAwait(false);
        var reproduced = AssetLiabilityEngine.Build(inputs);
        if (!Reproduces(retained, reproduced))
            throw new ArgumentException($"Run {retained.RunId} ({retained.MethodologyVersion}) does not reproduce from its retained inputs under "
                + $"{AssetLiabilityEngine.MethodologyVersion}, so differences could not be attributed to an alternative. Run the analysis again and use the new run.", nameof(baseRun));

        var results = new List<AlmAlternativeResultDto>();
        foreach (var alternative in request.Alternatives)
        {
            ct.ThrowIfCancellationRequested();
            results.Add(await EvaluateOneAsync(inputs, reproduced, alternative, ct).ConfigureAwait(false));
        }

        return new(string.IsNullOrWhiteSpace(request.RunId) ? Guid.NewGuid().ToString("D") : request.RunId.Trim(), MethodologyVersion,
            AssetLiabilityEngine.MethodologyVersion, scope, retained.RunId, retained.GeneratedAt, retained.AnalysisStart, retained.HorizonEnd,
            retained.HoldingsBatchId, retained.HoldingsContentHash, retained.LiabilityProfileId, retained.LiabilityProfileVersion,
            retained.LiabilityProfileContentSha256, results,
            [
                "Alternatives are hypothetical. They create no order, holding, journal, transfer or mandate change, and carry no execution authority.",
                "Trades settle on the analysis start at the stated clean price plus modeled accrued interest. The price is an assumption: it does not establish that a sale or purchase could be completed at that price or size.",
                "Retained holdings keep their retained value per face. A trade priced away from that value changes surplus by the difference.",
                "An assumed call or put is not a confirmed or predicted exercise. It is evaluated for funding only; economic value and rate exposure stay unavailable because the shared bond model does not value the exercised cash flows. The statement below that calls and puts are not assumed applies to every other holding.",
                "Directions compare one measure at a time. They are not weighted, combined or a recommendation, and they do not cover credit, concentration, tax or mandate eligibility.",
                .. retained.FundingStresses is { Count: > 0 } ? (string[])["Each funding stress compares the original and changed contractual ladders under the same assumptions. The comparisons do not reprice the portfolios."] : [],
                .. reproduced.Limitations
            ], _clock.GetUtcNow());
    }

    private async Task<AlmEngineInputs> RebuildInputsAsync(AssetLiabilityAnalysisSnapshotDto snapshot, CancellationToken ct)
    {
        var (request, result) = (snapshot.Request, snapshot.Result);
        var errors = AssetLiabilityEngine.ValidateFundingStresses(request.FundingStresses);
        if (errors.Count > 0)
            throw new ArgumentException(string.Join(" ", errors), nameof(snapshot));
        var profile = result.ArrangementLiability?.Profile ?? request.Liabilities
            ?? throw new ArgumentException("The base run retains no liability profile.");
        // Discount issues are already part of the retained issues; a changed or missing curve fails the reproduction check.
        var discount = await AssetLiabilityAnalysisService.ResolveDiscountAsync(curves, request.LiabilityDiscount, result.AnalysisStart,
            request.Context.KnownAt!.Value, [], ct).ConfigureAwait(false);
        var additional = await AssetLiabilityAnalysisService.ResolveAdditionalDiscountsAsync(curves, request, discount, result.AnalysisStart,
            request.Context.KnownAt.Value, [], ct).ConfigureAwait(false);
        return new(result.RunId, result.Scope, request.Context, result.AnalysisStart, result.HorizonEnd, result.HoldingsBatchId,
            result.HoldingsContentHash, profile, discount, result.Assets, request.OpeningLiquidity, request.Buckets, request.ParallelShiftBps,
            request.SteepeningPillars ?? BondPortfolioRiskService.DefaultSteepeningPillars(DateOnly.FromDateTime(request.Context.AsOf.UtcDateTime)),
            request.Dv01MatchTolerancePercent, result.Issues, result.GeneratedAt)
        {
            HoldingsPopulationIncomplete = result.HoldingsPopulationIncomplete,
            KeyRates = AlmEconomics.KeyRates(result.AnalysisStart, request.KeyRateTenorsYears ?? AlmKeyRateDefaults.TenorsYears),
            FundingStresses = request.FundingStresses ?? [],
            Reinvestment = request.Reinvestment ?? [],
            AssetSpreadWideningBps = request.AssetSpreadWideningBps,
            AdditionalDiscounts = additional
        };
    }

    /// <summary>Compares every retained measure and the discount identity, not only the headline values.</summary>
    private static bool Reproduces(AssetLiabilityAnalysisResult retained, AssetLiabilityAnalysisResult rebuilt)
    {
        // Historical snapshots have no retained-cash schedule anywhere. If even one
        // schedule was retained, require the complete new evidence to reproduce.
        var legacy = retained.Ladders.All(l => l.RetainedFunding is null)
            && (retained.FundingStresses ?? []).All(s => s.Currencies.All(c => c.RetainedFunding is null));
        if (legacy)
        {
            rebuilt = rebuilt with
            {
                Ladders = rebuilt.Ladders.Select(l => l with { RetainedFunding = null }).ToArray(),
                FundingStresses = rebuilt.FundingStresses?.Select(s => s with
                {
                    Currencies = s.Currencies.Select(c => c with { RetainedFunding = null }).ToArray()
                }).ToArray()
            };
        }
        string Measures(AssetLiabilityAnalysisResult r) => JsonSerializer.Serialize(
            new
            {
                r.MethodologyVersion,
                r.LiabilityProfileContentSha256,
                r.LiabilityDiscount,
                r.AdditionalLiabilityDiscounts,
                r.Liabilities,
                r.Ladders,
                r.EconomicPositions,
                r.Immunization,
                // Older receipts predate headroom. Never ignore a value that was actually retained.
                Resilience = retained.FundingResilience is null ? null : r.FundingResilience,
                r.FundingStresses
            });
        return string.Equals(Measures(retained), Measures(rebuilt), StringComparison.Ordinal);
    }

    private async Task<AlmAlternativeResultDto> EvaluateOneAsync(AlmEngineInputs inputs, AssetLiabilityAnalysisResult baseline,
        AlmPortfolioAlternativeDto alternative, CancellationToken ct)
    {
        var issues = new List<string>();
        var notes = new List<string>();
        var assets = inputs.Assets.ToDictionary(a => a.SecurityId);
        var trades = new List<AlmTradeEvidenceDto>();
        var exercises = new List<AlmExerciseEvidenceDto>();
        var cash = new Dictionary<string, decimal>(StringComparer.Ordinal);

        foreach (var contribution in alternative.Contributions ?? [])
        {
            cash[contribution.Currency] = cash.GetValueOrDefault(contribution.Currency) + contribution.Amount;
            notes.Add($"{Text(contribution.Amount)} {contribution.Currency} of new money is assumed from '{contribution.Source}'. It is included in cash on the analysis start but is not settled.");
        }
        foreach (var trade in alternative.Trades)
        {
            ct.ThrowIfCancellationRequested();
            if (await ApplyTradeAsync(inputs, assets, trade, issues, ct).ConfigureAwait(false) is not { } evidence)
                continue;
            trades.Add(evidence);
            cash[evidence.Currency] = cash.GetValueOrDefault(evidence.Currency) + evidence.CashChange;
        }
        foreach (var assumption in alternative.Exercises ?? [])
        {
            ct.ThrowIfCancellationRequested();
            if (await ApplyExerciseAsync(inputs, assets, assumption, issues, notes, ct).ConfigureAwait(false) is { } evidence)
                exercises.Add(evidence);
        }

        // Cash moves only through one sourced opening row; without it the effect on liquidity is unknown, not zero.
        var opening = inputs.OpeningLiquidity.ToList();
        foreach (var (currency, change) in cash)
        {
            var rows = opening.Where(o => o.Currency == currency).ToArray();
            if (rows.Length != 1)
            {
                issues.Add($"The base run does not have exactly one settled {currency} opening row, so {currency} cash after this alternative is unknown.");
                continue;
            }
            var after = rows[0] with { Amount = rows[0].Amount + change, Source = $"{rows[0].Source}; hypothetical change {Text(change)}" };
            opening[opening.IndexOf(rows[0])] = after;
            if (after.Amount < 0m)
                notes.Add($"{currency} cash is {Text(-after.Amount)} below zero on the analysis start after this alternative. No financing is assumed.");
        }
        if (issues.Count > 0)
            return new(alternative, AlmAlternativeStatus.Unavailable, false, trades, exercises, [], [], [], [], [], issues, notes);

        var changed = AssetLiabilityEngine.Build(inputs with { Assets = assets.Values.ToArray(), OpeningLiquidity = opening });
        var currencies = changed.EconomicPositions.Select(p => p.Currency).Union(baseline.EconomicPositions.Select(p => p.Currency), StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).Select(currency =>
            {
                var (before, after) = (Measures(baseline, currency), Measures(changed, currency));
                return new AlmAlternativeCurrencyDto(currency, before, after, Effects(before, after));
            }).ToArray();
        ct.ThrowIfCancellationRequested();
        var stresses = CompareStresses(baseline, changed, notes);
        return new(alternative, AlmAlternativeStatus.Evaluated, changed.IsComplete && stresses.All(s => s.IsComplete), trades, exercises, currencies, CheckChanges(baseline, changed),
            changed.EconomicPositions, changed.Ladders, changed.Immunization, changed.Issues, notes)
        {
            FundingStressComparisons = stresses.Length == 0 ? null : stresses
        };
    }

    private static AlmAlternativeStressDto[] CompareStresses(AssetLiabilityAnalysisResult baseline, AssetLiabilityAnalysisResult changed, List<string> notes)
    {
        // Use the engine's native, rounded increment. A missing path is not a zero requirement.
        static decimal? InitialFunding(AlmRetainedFundingDto? path)
            => path is { RequiredFunding: 0m } ? 0m : path?.Observations.FirstOrDefault(o => o.Increment > 0m)?.Increment;

        // First attainment of the rounded requirement can precede the lowest raw balance.
        static DateOnly? FirstFullFunding(AlmRetainedFundingDto? path)
            => path is { RequiredFunding: > 0m }
                ? path.Observations.First(o => o.RequiredToDate == path.RequiredFunding).Date
                : null;

        // Both builds receive the very same validated, ordered definitions. Compare stressed to stressed,
        // not ClosingLiquidityChange (which compares each stress to its own unstressed portfolio).
        var rows = new List<AlmAlternativeStressDto>();
        foreach (var before in baseline.FundingStresses ?? [])
        {
            var after = changed.FundingStresses!.Single(s => s.Definition.Name == before.Definition.Name);
            notes.AddRange(before.Notes.Select(note => $"{before.Definition.Name} (base): {note}"));
            notes.AddRange(after.Notes.Select(note => $"{after.Definition.Name} (alternative): {note}"));
            var currencies = before.Currencies.Select(c => c.Currency).Union(after.Currencies.Select(c => c.Currency), StringComparer.Ordinal);
            foreach (var currency in currencies.Order(StringComparer.Ordinal))
            {
                var left = before.Currencies.SingleOrDefault(c => c.Currency == currency);
                var right = after.Currencies.SingleOrDefault(c => c.Currency == currency);
                var complete = left is { IsComplete: true, ClosingLiquidity: not null }
                    && right is { IsComplete: true, ClosingLiquidity: not null };
                var basePath = complete ? left?.RetainedFunding : null;
                var alternativePath = complete ? right?.RetainedFunding : null;
                rows.Add(new(before.MethodologyVersion, before.Definition, currency,
                    left?.IsComplete == true ? left.ClosingLiquidity : null,
                    right?.IsComplete == true ? right.ClosingLiquidity : null,
                    left?.IsComplete == true ? left.FirstShortfallDate : null,
                    right?.IsComplete == true ? right.FirstShortfallDate : null,
                    complete, [.. left?.Issues ?? [], .. right?.Issues ?? [],
                        .. complete ? Array.Empty<string>() : new[] { "A complete stressed ladder is required for both portfolios." }])
                {
                    BaseInitialFunding = InitialFunding(basePath),
                    AlternativeInitialFunding = InitialFunding(alternativePath),
                    BaseRequiredFunding = basePath?.RequiredFunding,
                    AlternativeRequiredFunding = alternativePath?.RequiredFunding,
                    BaseFullFundingDate = FirstFullFunding(basePath),
                    AlternativeFullFundingDate = FirstFullFunding(alternativePath)
                });
            }
        }
        return rows.ToArray();
    }

    private async Task<AlmTradeEvidenceDto?> ApplyTradeAsync(AlmEngineInputs inputs, Dictionary<Guid, AlmAssetPositionDto> assets,
        AlmAlternativeTradeDto trade, List<string> issues, CancellationToken ct)
    {
        assets.TryGetValue(trade.SecurityId, out var held);
        if (held is { CashFlowsUnavailable: true })
        {
            // Trading it away would replace unresolved holding evidence with firm cash and complete the ladder.
            issues.Add($"Security {trade.SecurityId}: the retained holding has unresolved terms or receipts, so a trade in it cannot be evaluated.");
            return null;
        }
        var purchase = Calculation(inputs, trade.SecurityId, Math.Abs(trade.FaceChange)) with
        {
            CleanPricePer100 = trade.CleanPricePer100,
            QuoteSettlementDate = inputs.AnalysisStart
        };
        BondWorkflowResult? priced;
        if (held is null)
        {
            var valued = await BondPortfolioRiskService.HypotheticalPurchaseAsync(bonds, purchase, new BondPortfolioRiskRequest(inputs.Context,
                inputs.ParallelShiftBps, inputs.AssetSpreadWideningBps ?? 0m, inputs.SteepeningPillars), ct).ConfigureAwait(false);
            priced = valued?.Baseline;
            if (valued is { Baseline.IsBlocked: false } value)
                assets[trade.SecurityId] = await AssetLiabilityAnalysisService.BuildAssetAsync(bonds, value.Position, inputs.AnalysisStart,
                    inputs.KeyRates, ct).ConfigureAwait(false);
        }
        else
            priced = await bonds.CalculateAsync(purchase, ct).ConfigureAwait(false);

        if (priced is null || priced.IsBlocked || priced.DirtyConsideration is not { } dirty || priced.AccruedInterest is not { } accrued)
        {
            var reason = priced is null ? "it is not available in Security Master at the retained cutoffs"
                : string.Join(" ", priced.Issues.Where(i => i.BlocksCalculation).Select(i => i.Reason).DefaultIfEmpty("settlement or accrued interest is unavailable"));
            issues.Add($"Security {trade.SecurityId}: the trade cannot be priced: {reason}");
            return null;
        }
        var before = held?.SignedOriginalFace ?? 0m;
        var after = before + trade.FaceChange;
        if (held is not null)
        {
            if (held.Currency != priced.Currency)
            {
                issues.Add($"Security {trade.SecurityId}: the retained holding is in {held.Currency} but its terms are in {priced.Currency}.");
                return null;
            }
            if (after == 0m)
                assets.Remove(trade.SecurityId);
            else
                assets[trade.SecurityId] = Scale(held, after);
        }
        var cost = LedgerCurrencyRounding.RoundCurrency(trade.TransactionCost, priced.Currency);
        return new(trade.SecurityId, priced.Currency, before, after, accrued, dirty, cost,
            (trade.FaceChange > 0m ? -dirty : dirty) - cost);
    }

    /// <summary>Every retained measure of a position is linear in held face, so a resized holding needs no repricing.</summary>
    private static AlmAssetPositionDto Scale(AlmAssetPositionDto held, decimal face)
    {
        // Multiply before dividing: a whole-number resize then stays exact.
        decimal By(decimal value) => value * face / held.SignedOriginalFace;
        return held with
        {
            SignedOriginalFace = face,
            PresentValue = held.PresentValue is { } value ? By(value) : null,
            Dv01 = held.Dv01 is { } dv01 ? By(dv01) : null,
            Scenarios = held.Scenarios.Select(s => s with
            {
                PresentValue = s.PresentValue is { } pv ? By(pv) : null,
                Change = s.Change is { } change ? By(change) : null
            }).ToArray(),
            CashFlows = held.CashFlows.Select(f => f with { Interest = By(f.Interest), Principal = By(f.Principal) }).ToArray(),
            KeyRateDv01s = held.KeyRateDv01s?.Select(k => k with { Dv01 = k.Dv01 is { } value ? By(value) : null }).ToArray()
        };
    }

    /// <summary>
    /// Replaces every receipt after the exercise date with one redemption of the remaining principal at the declared
    /// price. Unsupported entitlements stop the alternative rather than approximate the redemption.
    /// </summary>
    private async Task<AlmExerciseEvidenceDto?> ApplyExerciseAsync(AlmEngineInputs inputs, Dictionary<Guid, AlmAssetPositionDto> assets,
        AlmExerciseAssumptionDto assumption, List<string> issues, List<string> notes, CancellationToken ct)
    {
        AlmExerciseEvidenceDto? Refuse(string reason)
        {
            issues.Add($"Security {assumption.SecurityId}: the assumed {assumption.Kind.ToString().ToLowerInvariant()} on {assumption.ExerciseDate:yyyy-MM-dd} cannot be evaluated: {reason}");
            return null;
        }
        if (!assets.TryGetValue(assumption.SecurityId, out var asset))
            return Refuse("the security is not held after the declared trades.");
        if (asset.SignedOriginalFace < 0m || asset.CashFlowsUnavailable)
            return Refuse("it needs a long holding with a known schedule.");
        var model = await bonds.CalculateAsync(Calculation(inputs, asset.SecurityId, asset.SignedOriginalFace), ct).ConfigureAwait(false);
        if (model is null || model.IsBlocked)
            return Refuse("the bond terms are unavailable at the retained cutoffs.");
        var flows = model.CashFlows.Where(f => f.PaymentDate > inputs.AnalysisStart).ToArray();
        if (!SameReceipts(asset, flows))
            return Refuse("the terms available now give a different schedule from the retained run.");
        var kind = assumption.Kind.ToString();
        var date = assumption.ExerciseDate;
        if (model.ExerciseScenarios.FirstOrDefault(e => e.Kind == kind && e.ExerciseDate == date) is not { } exercise)
        {
            var dates = model.ExerciseScenarios.Where(e => e.Kind == kind).Select(e => e.ExerciseDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray();
            return Refuse(dates.Length == 0 ? $"the terms declare no supported {kind.ToLowerInvariant()} dates."
                : $"declared {kind.ToLowerInvariant()} dates are {string.Join(", ", dates.Take(12))}{(dates.Length > 12 ? " and later dates" : "")}.");
        }
        if (flows.Any(f => f.IsForecast || f.IndexRatio != 1m))
            return Refuse("floating and inflation-linked redemptions are not supported.");
        if (flows.Any(f => f.AccrualStart < date && date < f.AccrualEnd))
            return Refuse("the date falls inside a coupon period, and accrued interest on redemption is not supported.");
        if (flows.Any(f => f.AccrualEnd <= date && f.PaymentDate > date))
            return Refuse("a coupon earned by that date is paid after it, and that entitlement is not supported.");
        var later = flows.Where(f => f.PaymentDate > date).ToArray();
        var principal = later.Sum(f => f.Principal);
        if (principal <= 0m)
            return Refuse("no principal remains outstanding on that date.");

        var redemption = LedgerCurrencyRounding.RoundCurrency(BondExerciseEconomics.RedemptionCash(principal, exercise.RedemptionPrice), asset.Currency);
        if (exercise.LatestNoticeDate is { } notice && notice < DateOnly.FromDateTime(inputs.Context.AsOf.UtcDateTime))
            notes.Add($"Security {asset.SecurityId}: the notice deadline for this exercise was {notice:yyyy-MM-dd}. Check whether notice was given.");
        notes.Add($"Security {asset.SecurityId} is assumed redeemed on {date:yyyy-MM-dd}; this exercise is not confirmed. Its economic value and rate exposure are unavailable.");
        assets[asset.SecurityId] = asset with
        {
            PresentValue = null,
            Dv01 = null,
            Scenarios = [],
            KeyRateDv01s = null,
            CashFlows = [.. asset.CashFlows.Where(f => f.PaymentDate <= date),
                // Contingent, so it is reported with forecast rather than contractual receipts.
                new AlmAssetCashFlowDto(asset.SecurityId, date, asset.Currency, 0m, redemption, IsForecast: true)],
            Issues = [.. asset.Issues, $"Receipts assume a full {kind.ToLowerInvariant()} on {date:yyyy-MM-dd}."]
        };
        return new(asset.SecurityId, assumption.Kind, date, exercise.RedemptionPrice, redemption, later.Sum(f => f.Interest), exercise.LatestNoticeDate);
    }

    private static bool SameReceipts(AlmAssetPositionDto asset, IReadOnlyList<BondWorkflowCashFlow> flows)
    {
        var left = asset.CashFlows.GroupBy(f => f.PaymentDate).ToDictionary(g => g.Key, g => (Interest: g.Sum(f => f.Interest), Principal: g.Sum(f => f.Principal)));
        var right = flows.GroupBy(f => f.PaymentDate).ToDictionary(g => g.Key, g => (Interest: g.Sum(f => f.Interest), Principal: g.Sum(f => f.Principal)));
        return left.Count == right.Count && left.All(row => right.TryGetValue(row.Key, out var other)
            && Math.Abs(row.Value.Interest - other.Interest) <= ReceiptTolerance && Math.Abs(row.Value.Principal - other.Principal) <= ReceiptTolerance);
    }

    /// <summary>A calculation at the retained cutoffs; the terms version is resolved per security, not taken from another bond.</summary>
    private static BondWorkflowRequest Calculation(AlmEngineInputs inputs, Guid securityId, decimal face)
        => new(securityId, inputs.Context with { SecurityVersion = null }, face) { AccountId = inputs.Scope.AccountId };

    private static AlmAlternativeMeasuresDto Measures(AssetLiabilityAnalysisResult result, string currency)
    {
        var position = result.EconomicPositions.SingleOrDefault(p => p.Currency == currency);
        var ladder = result.Ladders.SingleOrDefault(l => l.Currency == currency);
        var keyRates = position?.KeyRates;
        return new(position?.SettledCash, position?.SurplusIncludingCash, position?.FundingRatioIncludingCash, position?.NetDv01,
            keyRates is { Count: > 0 } && keyRates.All(k => k.NetDv01 is not null) ? keyRates.Max(k => Math.Abs(k.NetDv01!.Value)) : null,
            position?.DurationGap, ladder?.ClosingLiquidity, ladder?.FirstShortfallDate, ladder is { IsComplete: true } ? ladder.LargestShortfall ?? 0m : null)
        { FundingHeadroom = result.FundingResilience?.FirstOrDefault(f => f.Currency == currency)?.Headroom };
    }

    private static AlmAlternativeEffectDto[] Effects(AlmAlternativeMeasuresDto before, AlmAlternativeMeasuresDto after) =>
    [
        Effect(AlmAlternativeMeasure.FundingShortfall, before.LargestShortfall, after.LargestShortfall, higherIsBetter: false),
        // Two portfolios without a shortfall can differ widely in how close they come to one.
        Effect(AlmAlternativeMeasure.FundingHeadroom, before.FundingHeadroom, after.FundingHeadroom, higherIsBetter: true),
        Effect(AlmAlternativeMeasure.SurplusIncludingCash, before.SurplusIncludingCash, after.SurplusIncludingCash, higherIsBetter: true),
        Effect(AlmAlternativeMeasure.ParallelRateExposure, Size(before.NetDv01), Size(after.NetDv01), higherIsBetter: false),
        Effect(AlmAlternativeMeasure.KeyRateExposure, before.LargestNetKeyRateDv01, after.LargestNetKeyRateDv01, higherIsBetter: false)
    ];

    private static decimal? Size(decimal? value) => value is { } v ? Math.Abs(v) : null;

    private static AlmAlternativeEffectDto Effect(AlmAlternativeMeasure measure, decimal? before, decimal? after, bool higherIsBetter)
        => (after - before) is not { } change ? new(measure, AlmEffectDirection.Unavailable, null)
            : new(measure, change == 0m ? AlmEffectDirection.Unchanged : change > 0m == higherIsBetter ? AlmEffectDirection.Improved : AlmEffectDirection.Worsened, change);

    private static AlmCheckChangeDto[] CheckChanges(AssetLiabilityAnalysisResult before, AssetLiabilityAnalysisResult after)
    {
        var left = before.Immunization.ToDictionary(c => (c.Currency, c.Condition));
        var right = after.Immunization.ToDictionary(c => (c.Currency, c.Condition));
        return left.Keys.Union(right.Keys).Select(key =>
        {
            left.TryGetValue(key, out var was);
            right.TryGetValue(key, out var now);
            return new AlmCheckChangeDto(key.Currency, key.Condition, was?.Status, now?.Status, now?.Detail ?? "This check no longer applies.");
        }).Where(c => c.Base != c.Alternative).ToArray();
    }

    private static void Validate(AssetLiabilityAlternativesRequest request, AssetLiabilityAnalysisResult retained)
    {
        if (request.Alternatives is not { Count: > 0 and <= MaxAlternatives } || request.Alternatives.Any(a => a is null || string.IsNullOrWhiteSpace(a.Name) || a.Trades is null))
            throw new ArgumentException($"Supply 1 to {MaxAlternatives} named alternatives, each with a trades list (which may be empty).", nameof(request));
        if (request.Alternatives.GroupBy(a => a.Name.Trim(), StringComparer.Ordinal).Any(g => g.Count() > 1))
            throw new ArgumentException("Alternative names must be unique.", nameof(request));
        var held = retained.Assets.ToDictionary(a => a.SecurityId, a => a.SignedOriginalFace);
        foreach (var alternative in request.Alternatives)
        {
            void Refuse(string reason) => throw new ArgumentException($"Alternative '{alternative.Name}': {reason}", nameof(request));
            var exercises = alternative.Exercises ?? [];
            var contributions = alternative.Contributions ?? [];
            if (alternative.Trades.Count + exercises.Count + contributions.Count == 0)
                Refuse("it changes nothing; add a trade, new money or an assumed exercise.");
            if (alternative.Trades.Count > MaxTrades || exercises.Count > MaxTrades || contributions.Count > MaxTrades)
                Refuse($"at most {MaxTrades} trades, exercises and contributions are supported.");
            if (alternative.Trades.Any(t => t is null || t.SecurityId == Guid.Empty || t.FaceChange == 0m || t.CleanPricePer100 <= 0m || t.TransactionCost < 0m))
                Refuse("each trade needs a security, a non-zero face change, a positive clean price and a non-negative cost.");
            if (alternative.Trades.GroupBy(t => t.SecurityId).Any(g => g.Count() > 1))
                Refuse("combine trades in the same security into one row.");
            foreach (var trade in alternative.Trades)
            {
                var face = held.GetValueOrDefault(trade.SecurityId);
                // Long positions may grow or shrink to zero; short ones may only be reduced to zero.
                if (face >= 0m ? face + trade.FaceChange < 0m : trade.FaceChange < 0m || face + trade.FaceChange > 0m)
                    Refuse($"security {trade.SecurityId} has {Text(face)} face; a trade cannot open, extend or reverse a short holding.");
            }
            if (exercises.Any(e => e is null || e.SecurityId == Guid.Empty || !Enum.IsDefined(e.Kind) || e.ExerciseDate <= retained.AnalysisStart)
                || exercises.GroupBy(e => e.SecurityId).Any(g => g.Count() > 1))
                Refuse("assume at most one exercise per security, dated after the analysis start.");
            if (contributions.Any(c => c is null || c.Currency is not { Length: 3 } || !c.Currency.All(char.IsAsciiLetterUpper) || c.Amount <= 0m || string.IsNullOrWhiteSpace(c.Source)))
                Refuse("each contribution needs an ISO currency, a positive amount and a stated source.");
        }
    }

    private static string Text(decimal value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}
