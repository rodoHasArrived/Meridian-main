using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Services;

/// <summary>Assembles period accounting-event inputs from Security Master and asset-operations services.</summary>
public sealed partial class SecurityMasterAccountingEventSourceAdapter : ISecurityMasterAccountingEventSourceAdapter
{
    private readonly ISecurityMasterQueryService? _securityMasterQueryService;
    private readonly IAssetOperationsQueryService? _assetOperationsQueryService;
    private readonly ISecurityActualCashActivitySource? _actualCashActivitySource;
    private readonly ISecurityTermsValidTimeReader? _validTime;
    private readonly IBondWorkflowService? _bondWorkflow;
    private readonly IAccountBondHoldingsSource? _holdings;

    public SecurityMasterAccountingEventSourceAdapter(
        ISecurityMasterQueryService? securityMasterQueryService = null,
        IAssetOperationsQueryService? assetOperationsQueryService = null,
        ISecurityActualCashActivitySource? actualCashActivitySource = null,
        ISecurityTermsValidTimeReader? validTime = null,
        IBondWorkflowService? bondWorkflow = null,
        IAccountBondHoldingsSource? holdings = null)
    {
        _securityMasterQueryService = securityMasterQueryService;
        _assetOperationsQueryService = assetOperationsQueryService;
        _actualCashActivitySource = actualCashActivitySource;
        // ADR-034: with a valid-time reader the accrual reads the terms valid at period end; without
        // one it reads the latest recorded terms, as before.
        _validTime = validTime;
        _bondWorkflow = bondWorkflow;
        _holdings = holdings;
    }

    public async Task<SecurityMasterAccountingEventRequest?> BuildRequestAsync(
        StrategyRunDetail detail,
        ReconciliationRunRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(detail);
        ArgumentNullException.ThrowIfNull(request);

        if (_securityMasterQueryService is null)
        {
            return null;
        }

        var positions = CollectPositions(detail, out var sourceIssues);
        if (positions.Count == 0 && sourceIssues.Count == 0)
        {
            return null;
        }

        var (periodStart, periodEnd) = ResolvePeriod(detail);
        if (positions.Count == 0)
            return new(request.RunId, periodStart, periodEnd, [], [], AmountTolerance: request.AmountTolerance)
            { SourceCoverageIssues = sourceIssues, StrictHistoricalPreview = request.StrictHistoricalPreview };
        var definitions = new Dictionary<Guid, SecurityEconomicDefinitionRecord>();
        var coverage = new List<SecurityAccountingTermsCoverage>();
        var histories = new Dictionary<Guid, AccountingTermsHistory>();
        foreach (var securityId in positions.Select(static position => position.SecurityId!.Value).Distinct())
        {
            ct.ThrowIfCancellationRequested();
            var (definition, terms, history) = await ReadPeriodCorrectTermsAsync(
                securityId, periodStart, periodEnd, ct).ConfigureAwait(false);
            var validity = terms?.Validity;
            coverage.Add(new(securityId, periodStart, periodEnd, history, validity?.StreamVersion ?? definition?.Version,
                UsedCompatibilityFallback: validity is null && definition is not null,
                ChangedWithinPeriodAt: validity?.ChangedWithinPeriodAt));
            if (definition is not null)
                definitions[securityId] = definition;
            if (terms is not null)
                histories[securityId] = terms;
        }

        // Positions whose definition lookup MISSED are deliberately retained: the request still
        // carries them (with no matching security) so the event service records a High-severity
        // SECURITY_ACCOUNTING_RULE_MISSING completeness issue for each. Returning null here — or
        // filtering them out below — would silently suppress expected events AND the break for a
        // held security whose Security Master definition is unavailable.
        var securities = definitions.Values
            .Select(definition => ToAccountingSecurity(definition) with
            {
                SourceVersion = definition.Version,
                TermsValidity = histories.GetValueOrDefault(definition.SecurityId)?.Validity,
                TermsHistory = histories.GetValueOrDefault(definition.SecurityId)
            })
            .ToArray();

        var factorSchedule = BuildFactorSchedule(definitions.Values, periodStart, periodEnd);
        if (factorSchedule.Count > 0)
        {
            positions = await ResolveDurablePositionsAsync(positions, factorSchedule, ct)
                .ConfigureAwait(false);
        }

        var resolvedPositions = positions
            .Where(static position => position.SecurityId is not null)
            .GroupBy(
                static position => $"{position.SecurityId!.Value:N}|{position.AccountId}|{position.Symbol}|{position.PositionId:N}|{position.IsShort}|{position.SourceQuantityUnit}|{position.SourceQuantityMultiplier}|{position.SourceQuantityCurrency}",
                StringComparer.OrdinalIgnoreCase)
            .Select(static group =>
            {
                var first = group.First();
                return new SecurityMasterAccountingPosition(
                    first.Symbol,
                     first.SecurityId,
                     first.AccountId,
                     group.Sum(static position => position.ParAmount),
                     PositionId: first.PositionId,
                     PositionVersion: first.PositionVersion)
                {
                    // The durable position's original face is identity-scoped (every row in the
                    // group shares the position id), so it carries through unsummed.
                    OriginalFaceAmount = first.OriginalFaceAmount,
                    SourceQuantityUnit = first.SourceQuantityUnit,
                    SourceQuantityMultiplier = first.SourceQuantityMultiplier,
                    SourceQuantityCurrency = first.SourceQuantityCurrency,
                    FaceChanges = group.All(static row => row.FaceChanges is not null)
                        ? group.SelectMany(static row => row.FaceChanges!).ToArray() : null,
                    IsShort = first.IsShort
                };
            })
            .Where(static position => position.ParAmount != 0m)
            .ToArray();

        if (resolvedPositions.Length == 0)
        {
            return null;
        }

        var knownAt = (detail.Portfolio?.AsOf ?? detail.Ledger?.AsOf ?? detail.Summary.CompletedAt ?? detail.Summary.StartedAt).ToUniversalTime();
        await ResolveCouponSchedulesAsync(resolvedPositions, securities, coverage, periodStart, periodEnd, knownAt, ct).ConfigureAwait(false);

        // Cash sources use an inclusive last day. A null source and an empty successful
        // response are distinct, including for partially covered multi-account runs.
        var lastCashDateInclusive = periodEnd.AddDays(-1);
        var cash = _actualCashActivitySource is ICoveredSecurityActualCashActivitySource covered
            ? await covered.GetEvidenceAsync(resolvedPositions, periodStart, lastCashDateInclusive, ct).ConfigureAwait(false)
            : null;
        var actualActivity = cash?.Rows ?? (_actualCashActivitySource is null
            ? null
            : await _actualCashActivitySource.GetActualActivityAsync(resolvedPositions, periodStart, lastCashDateInclusive, ct)
                .ConfigureAwait(false));

        return new SecurityMasterAccountingEventRequest(
            request.RunId,
            periodStart,
            periodEnd,
            securities,
            resolvedPositions,
            FactorSchedule: factorSchedule.Count > 0 ? factorSchedule : null,
            ActualActivity: actualActivity,
            AmountTolerance: request.AmountTolerance)
        {
            UnavailableCashAccounts = cash?.UnavailableAccounts,
            SourceCoverageIssues = sourceIssues,
            TermsCoverage = coverage,
            StrictHistoricalPreview = request.StrictHistoricalPreview
        };
    }

    private async Task<(SecurityEconomicDefinitionRecord? Definition, AccountingTermsHistory? Terms,
        SecurityTermsHistoryStatus History)> ReadPeriodCorrectTermsAsync(
        Guid securityId, DateOnly periodStart, DateOnly periodEnd, CancellationToken ct)
    {
        var timeline = _validTime is null ? null
            : await _validTime.GetTimelineAsync(securityId, knownAt: null, ct).ConfigureAwait(false);
        var start = new DateTimeOffset(periodStart.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var end = new DateTimeOffset(periodEnd.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var terms = timeline is null ? null : AccountingTermsHistory.Build(securityId, timeline, start, end);
        if (terms?.Validity is null)
        {
            var history = terms is null ? SecurityTermsHistoryStatus.MissingReader
                : terms.Intervals.Count > 0 ? SecurityTermsHistoryStatus.Partial
                : SecurityTermsHistoryStatus.NoApplicableDefinition;
            var fallback = await _securityMasterQueryService!.GetEconomicDefinitionByIdAsync(securityId, ct).ConfigureAwait(false);
            return (fallback?.SecurityId == securityId ? fallback : null, terms, history);
        }

        var definition = terms.Intervals[^1].Sources[^1].Definition;
        var latest = timeline!.MaxBy(static segment => segment.StreamVersion)!;
        if (SecurityTermsValidTime.EconomicallyEqual(definition, latest.Definition))
        {
            // The projection can advance between reads. Keep its display data only if economics still agree.
            var projection = await _securityMasterQueryService!.GetEconomicDefinitionByIdAsync(securityId, ct).ConfigureAwait(false);
            if (projection?.SecurityId == securityId && SecurityTermsValidTime.EconomicallyEqual(definition, projection))
                definition = definition with { Identifiers = projection.Identifiers, DisplayName = projection.DisplayName };
        }

        return (definition, terms, terms.Change == AccrualChangeKind.IncompleteCoverage
            ? SecurityTermsHistoryStatus.Partial : SecurityTermsHistoryStatus.Complete);
    }

    private async Task<List<SecurityMasterAccountingPosition>> ResolveDurablePositionsAsync(
        IReadOnlyList<SecurityMasterAccountingPosition> positions,
        IReadOnlyList<SecurityFactorObservation> factorSchedule,
        CancellationToken ct)
    {
        if (_assetOperationsQueryService is null)
        {
            return positions.ToList();
        }

        // Durable ownership resolves as of each security's FACTOR OBSERVATION DATES, not one
        // period-wide date: an observation belongs to whichever position held the security on the
        // observation date, and resolving at the period's end could attach an early-month paydown
        // to a successor position opened after the observation. When the period's observations do
        // not all resolve to the SAME durable position (ownership changed between observations),
        // the run position stays unresolved rather than mislabeling any observation - the single
        // aggregated run position cannot faithfully represent a split-ownership period.
        var observationDates = factorSchedule
            .GroupBy(static factor => factor.SecurityId)
            .ToDictionary(
                static group => group.Key,
                static group => group.Select(static factor => factor.AsOfDate).Distinct().ToArray());

        var details = new Dictionary<Guid, AssetOperationsDetailDto?>();
        foreach (var securityId in positions
                     .Where(static position => position.SecurityId.HasValue)
                     .Select(static position => position.SecurityId!.Value)
                     .Where(observationDates.ContainsKey)
                     .Distinct())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                details[securityId] = await _assetOperationsQueryService
                    .GetOperationsAsync(securityId, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                details[securityId] = null;
            }
        }

        return positions.Select(position =>
        {
            if (position.SecurityId is not Guid securityId ||
                !details.TryGetValue(securityId, out var detail) ||
                !observationDates.TryGetValue(securityId, out var securityObservationDates))
            {
                return position;
            }

            if (detail is null)
            {
                // The security HAS in-period factor observations but the Asset Operations read
                // failed (or returned nothing), so ownership could not be verified at all. A
                // supplied identity (e.g. a ledger dimension PositionId) must not pass through as
                // if resolved — factor generation would post against an unverified, possibly stale
                // owner for the whole outage. Clearing the identity makes the paydown generator
                // fail closed with FACTOR_PAYDOWN_POSITION_REQUIRED instead.
                return position with { PositionId = null, PositionVersion = 1 };
            }

            BookPositionDto? resolved = null;
            foreach (var asOfDate in securityObservationDates)
            {
                var candidates = detail.BookPositions
                    .Where(candidate => candidate.SecurityId == securityId)
                    .Where(candidate => position.PositionId is Guid suppliedPositionId
                        ? candidate.PositionId == suppliedPositionId
                        : string.Equals(candidate.PrimaryAccountId?.Trim(), position.AccountId.Trim(), StringComparison.OrdinalIgnoreCase))
                    // Activity is judged AS OF the observation date by the effective window, not by
                    // the position's CURRENT lifecycle status: Asset Operations returns closed
                    // positions too, and a position that owned the security on the observation date
                    // but was closed afterwards still carries the historical paydown — requiring
                    // today's Active status would clear its identity and fail month-end
                    // reconciliation closed on FACTOR_PAYDOWN_POSITION_REQUIRED. A position closed
                    // BEFORE the observation date is already excluded by its EffectiveTo bound.
                    .Where(candidate => candidate.EffectiveFrom <= asOfDate &&
                        (candidate.EffectiveTo is null || candidate.EffectiveTo >= asOfDate))
                    .ToArray();

                if (candidates.Length != 1 ||
                    (resolved is not null && resolved.PositionId != candidates[0].PositionId))
                {
                    // Resolution RAN and could not confirm one active owner for every observation
                    // date — the supplied identity (e.g. a ledger dimension PositionId inactive on
                    // an observation date, or ownership split across observations) must not pass
                    // through, or every paydown and posting candidate would carry the exact stale
                    // position this resolver exists to prevent. The position returns explicitly
                    // UNRESOLVED; the paydown generator then fails closed with its
                    // FACTOR_PAYDOWN_POSITION_REQUIRED issue instead of posting against the wrong
                    // owner, and the operator resolves the ownership question.
                    return position with { PositionId = null, PositionVersion = 1 };
                }

                resolved = candidates[0];
            }

            if (resolved is null)
            {
                return position;
            }

            var durable = resolved;
            // Factor paydowns are computed against ORIGINAL face (factors are relative to it):
            // the run position's quantity may already be the factor-adjusted current face, so
            // when the durable book position retains its original/par face, that value — not the
            // run quantity — is the held face the paydown math must use. It rides a SEPARATE
            // paydown basis: ParAmount keeps the CURRENT outstanding balance (the run quantity),
            // which is what coupon accruals bill — replacing it with original face would
            // overstate expected interest and journal previews by the already-paid-down portion.
            // The generator falls back to ParAmount when the durable state records no face.
            return position with
            {
                PositionId = durable.PositionId,
                PositionVersion = durable.Version,
                OriginalFaceAmount = durable.CurrentEconomicState?.OriginalFaceAmount
                    ?? durable.CurrentEconomicState?.ParAmount
            };
        }).ToList();
    }

    private static string AccountKey(string key)
        => Guid.TryParse(key, out var guid) ? guid.ToString("D") : key.ToUpperInvariant();

    private static IReadOnlyList<StrategyFaceChange> ResolveFaceChanges(
        StrategyPositionAccountingEvidence position, IReadOnlyList<StrategyPositionAccountingEvidence>? ledger)
    {
        // The signed fill history is authoritative for a native paper position.
        // For a legacy snapshot, accept only one fully matching journal population.
        // Empty is an explicit coverage failure, never an implied full-month holding.
        if (position.FaceChanges is not null)
            return position.FaceChanges;
        if (ledger is null)
            return [];
        var matches = ledger.Where(row => row.SecurityId == position.SecurityId
            && string.Equals(row.FinancialAccountId, position.FinancialAccountId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(row.Symbol, position.Symbol, StringComparison.OrdinalIgnoreCase)
            && row.IsShort == position.IsShort && row.Quantity == position.Quantity
            && row.QuantityUnit == position.QuantityUnit && row.Multiplier == position.Multiplier
            && string.Equals(row.Currency, position.Currency, StringComparison.OrdinalIgnoreCase)
            && row.CoverageFailure is null).Take(2).ToArray();
        return matches is [{ FaceChanges: { } changes }] ? changes : [];
    }

    private static List<SecurityMasterAccountingPosition> CollectPositions(StrategyRunDetail detail,
        out IReadOnlyList<SecurityMasterAccountingIssueDto> sourceIssues)
    {
        var positions = new List<SecurityMasterAccountingPosition>();
        var issues = new List<SecurityMasterAccountingIssueDto>();
        sourceIssues = issues;
        var native = detail.Portfolio is { } portfolio &&
            (portfolio.HasRetainedAccountingPositionPopulation || portfolio.AccountingPositions.Count > 0)
                ? portfolio.AccountingPositions : detail.Ledger?.AccountingPositions;
        if (native is not null && (native.Count > 0 || detail.Portfolio?.HasRetainedAccountingPositionPopulation == true))
        {
            foreach (var position in native)
            {
                if (position.Quantity == 0m && position.MonetaryBasis == 0m && position.CoverageFailure is null)
                    continue;
                if (position.CoverageFailure is null && position.SecurityId is not null && position.SecurityId != Guid.Empty
                    && position.Quantity.HasValue && position.Quantity != 0m
                    && !string.IsNullOrWhiteSpace(position.Symbol) && !string.IsNullOrWhiteSpace(position.FinancialAccountId)
                    && Enum.TryParse<SecurityLotUnitKind>(position.QuantityUnit, out var unit) && Enum.IsDefined(unit)
                    && position.Multiplier is > 0m && position.Currency is not null)
                    positions.Add(new(position.Symbol.Trim().ToUpperInvariant(), position.SecurityId,
                        position.FinancialAccountId, Math.Abs(position.Quantity.Value))
                    {
                        IsShort = position.IsShort || position.Quantity.Value < 0m,
                        SourceQuantityUnit = unit,
                        SourceQuantityMultiplier = position.Multiplier,
                        FaceChanges = unit == SecurityLotUnitKind.FaceValue
                            ? ResolveFaceChanges(position, detail.Ledger?.AccountingPositions) : null,
                        SourceQuantityCurrency = position.Currency
                    });
                else
                    AddIssue(position.Symbol, position.FinancialAccountId,
                        position.CoverageFailure ?? "Retained native quantity, unit, multiplier, currency or security identity is incomplete.");
            }
            // Two spellings of one account could be duplicates of the same native
            // population. Never let both rows independently claim the same payment.
            var conflicting = positions.GroupBy(static position =>
                    (position.SecurityId, Account: AccountKey(position.AccountId), position.Symbol, position.IsShort))
                .Where(static group => group.Select(static position => (position.SourceQuantityUnit,
                    position.SourceQuantityMultiplier, Currency: position.SourceQuantityCurrency?.ToUpperInvariant(),
                    Account: position.AccountId.ToUpperInvariant())).Distinct().Count() > 1)
                .ToArray();
            foreach (var group in conflicting)
            {
                var first = group.First();
                AddIssue(first.Symbol, first.AccountId, "Retained native conventions disagree for the same position or the account has conflicting identifiers. No aggregate quantity was calculated.");
                foreach (var position in group)
                    positions.Remove(position);
            }
            return positions;
        }
        if (detail.Portfolio is not null)
            foreach (var position in detail.Portfolio.Positions.Where(static position => position.Quantity != 0))
                AddIssue(position.Symbol, position.AccountScopeId ?? detail.Portfolio.AccountScopeId,
                    "Legacy portfolio display quantity has no retained native-unit and security-identity evidence.");
        if (detail.Ledger is not null)
            foreach (var line in detail.Ledger.TrialBalance.Where(static line => line.Symbol is not null && line.Balance != 0m))
                AddIssue(line.Symbol!, line.FinancialAccountId ?? line.AccountScopeId ?? detail.Ledger.AccountScopeId,
                    "A monetary trial-balance amount cannot establish native units, par or position direction.");
        return positions;

        void AddIssue(string symbol, string? accountId, string reason) => issues.Add(new(
            "SM_RECON_POSITION_QUANTITY_UNAVAILABLE", "reconciliation-position-coverage", symbol, accountId,
            $"Expected corporate-action and income-event coverage is unavailable: {reason}", ReconciliationBreakSeverity.High));
    }

    internal static SecurityMasterAccountingSecurity ToAccountingSecurity(SecurityEconomicDefinitionRecord definition)
    {
        var economicTerms = definition.EconomicTerms;
        var coupon = GetObject(economicTerms, "coupon");
        var accrual = GetObject(economicTerms, "accrual");
        var maturity = GetObject(economicTerms, "maturity");
        var payment = GetObject(economicTerms, "payment");
        var structuredProduct = GetObject(economicTerms, "structuredProduct");
        var redemption = GetObject(economicTerms, "redemption");

        var couponType = ReadString(coupon, "couponType");
        var currentFactor = ReadDecimal(structuredProduct, "factor");
        var originalFace = ReadDecimal(structuredProduct, "notionalBalance");
        decimal? currentFace = originalFace is decimal face && currentFactor is decimal factor
            ? decimal.Round(face * factor, 6, MidpointRounding.AwayFromZero)
            : null;

        return new SecurityMasterAccountingSecurity(
            definition.SecurityId,
            ResolveSymbol(definition),
            ResolveAccountingAssetClass(definition),
            definition.Currency,
            new SecurityFixedIncomeTerms(
                CouponRate: ReadDecimal(coupon, "couponRate") ?? ReadDecimal(structuredProduct, "weightedAvgCoupon"),
                CouponType: NormalizeCouponType(couponType),
                DayCountConvention: ReadString(coupon, "dayCount") ?? ReadString(accrual, "dayCount"),
                PaymentFrequencyPerYear: ResolvePaymentFrequency(
                    ReadString(coupon, "paymentFrequency") ?? ReadString(payment, "paymentFrequency")),
                IssueDate: ReadDate(maturity, "issueDate"),
                DatedDate: ReadDate(maturity, "effectiveDate"),
                MaturityDate: ReadDate(maturity, "maturityDate"),
                AccrualStartDate: ReadDate(accrual, "accrualStartDate") ?? ReadDate(maturity, "effectiveDate"),
                CurrentFactor: currentFactor,
                OriginalFace: originalFace,
                CurrentFace: currentFace,
                // A retained TYPED factor schedule marks the security as factor-driven even when
                // no scalar factor or amortizing flag is present: a canonical StructuredCredit may
                // carry its whole factor history in factorScheduleEntries, and a later month with
                // no in-period observation must still gate on missing/stale factor coverage
                // instead of silently skipping the amortizing security.
                RequiresFactorSchedule: currentFactor is < 1m
                    || ReadBool(redemption, "isAmortizing") == true
                    || HasTypedFactorSchedule(definition)
                    // A securitized instrument without typed history must surface missing
                    // coverage, including older economic records with no history module.
                    || ResolveAccountingAssetClass(definition) == SecurityAccountingInstrumentClasses.AssetBackedSecurity)
            {
                CouponRateUnit = ReadDeclaredCouponRateUnit(definition),
                TermsAssetClass = ResolveTermsAssetClass(definition),
                IsStrip = ReadBool(structuredProduct, "isInterestOnly") == true
                    || ReadBool(structuredProduct, "isPrincipalOnly") == true
                    || SecurityStructuredCreditSupport.IsStripLabel(
                        ReadString(GetObject(economicTerms, "trancheContract"), "structuredCreditKind"))
            },
            ToAccountingRule(definition));
    }

    // The catalog class whose flat terms (and rate-field unit defaults) the record carries.
    private static string? ResolveTermsAssetClass(SecurityEconomicDefinitionRecord definition)
    {
        var name = string.IsNullOrWhiteSpace(definition.LegacyAssetClass) ? definition.TypeName : definition.LegacyAssetClass;
        return SecurityAssetClassCatalog.TryGet(name, out var descriptor) ? descriptor.AssetClass : null;
    }

    // The coupon unit the record declares in its retained flat terms' scheduleConventions block
    // (readable under ADR-024 increment 4a), or null when it declares none or cannot be read here.
    private static RateUnit? ReadDeclaredCouponRateUnit(SecurityEconomicDefinitionRecord definition)
    {
        if (ResolveTermsAssetClass(definition) is not { } assetClass)
            return null;
        if (definition.LegacyAssetSpecificTerms is not { } retained)
            return SecurityRecordRateUnit.ReadEconomic(definition.EconomicTerms);

        var declared = SecurityVersionedTerms.ReadDeclaredScheduleConventions(assetClass, retained);
        return declared.Status == SecurityDeclaredConventionsStatus.Declared
            ? RateUnitNormalizer.ParseCouponRateUnit(declared.Block.CouponRateUnit)
            : SecurityRecordRateUnit.Read(assetClass, retained);
    }

    private static SecurityAccountingRule? ToAccountingRule(SecurityEconomicDefinitionRecord definition)
    {
        var classification = ReadString(definition.CommonTerms, "accountingClassification") ??
            ReadString(definition.Classification, "accountingClassification");
        if (string.IsNullOrWhiteSpace(classification))
        {
            return null;
        }

        return new SecurityAccountingRule(classification.Trim(), "GAAP");
    }

    private static IReadOnlyList<SecurityFactorObservation> BuildFactorSchedule(
        IEnumerable<SecurityEconomicDefinitionRecord> definitions,
        DateOnly periodStart,
        DateOnly periodEnd)
    {
        var entries = new List<SecurityFactorObservation>();
        foreach (var definition in definitions)
        {
            var coveredDates = new HashSet<DateOnly>();
            var definitionStartCount = entries.Count;
            SecurityFactorObservation? latestPrePeriod = null;
            foreach (var schedule in EnumerateFactorScheduleArrays(definition))
            {
                foreach (var item in schedule.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var asOfDate = ReadDate(item, "asOfDate") ??
                        ReadDate(item, "factorDate") ??
                        ReadDate(item, "date");
                    var priorFactor = ReadDecimal(item, "priorFactor") ??
                        ReadDecimal(item, "previousFactor");
                    var currentFactor = ReadDecimal(item, "currentFactor") ??
                        ReadDecimal(item, "factor");
                    // Period end is EXCLUSIVE (ResolvePeriod supplies the next month's first day),
                    // so a month-boundary row surfaces in exactly one reconciliation.
                    if (asOfDate is null ||
                        asOfDate >= periodEnd ||
                        priorFactor is null ||
                        currentFactor is null)
                    {
                        continue;
                    }

                    var entry = new SecurityFactorObservation(
                        definition.SecurityId,
                        asOfDate.Value,
                        priorFactor.Value,
                        currentFactor.Value,
                        ReadString(item, "source") ?? ResolveProvenanceSourceSystem(definition) ?? "security-master",
                        ReadString(item, "evidenceLink") ?? ReadString(item, "evidenceId") ?? ReadString(item, "evidenceRoute"),
                        ReadString(item, "sourceContentHash") ??
                        ReadString(item, "contentHash") ??
                        ReadString(item, "sourceHash") ??
                        ReadString(definition.Provenance, "sourceContentHash") ??
                        HashFactorRow(item));

                    if (asOfDate < periodStart)
                    {
                        // Pre-period rows never enter the request as coverage — but the LATEST one
                        // is retained below when the security has no in-period observation at all,
                        // so the coverage classifier can report FACTOR_STALE instead of the
                        // indistinguishable FACTOR_SCHEDULE_MISSING.
                        if (latestPrePeriod is null || entry.AsOfDate > latestPrePeriod.AsOfDate)
                        {
                            latestPrePeriod = entry;
                        }

                        continue;
                    }

                    if (!coveredDates.Add(asOfDate.Value))
                    {
                        continue;
                    }

                    entries.Add(entry);
                }
            }

            // Typed factorScheduleEntries rows ({asOfDate, factor}) written by the canonical F#
            // StructuredCredit serializer carry no per-row priorFactor: the prior is the ORDERED
            // preceding entry's factor, derived over the whole array so an in-period row whose
            // predecessor falls outside the period still pairs correctly. The first observation
            // pairs against the original-face baseline of 1.0. Dates already asserted by an
            // explicit legacy row are skipped — the explicit prior is authoritative.
            // Typed rows carry no per-row evidence link. Their trustee-report reference is
            // retained on the same typed structured-product module. Missing evidence remains
            // missing and the paydown projector fails closed; the legacy copy cannot supply it.
            var typedRowEvidence = ReadString(GetObject(definition.EconomicTerms, "structuredProduct"), "factorScheduleReference");
            foreach (var schedule in EnumerateTypedFactorScheduleArrays(definition))
            {
                var typedRows = new List<(DateOnly AsOfDate, decimal Factor, JsonElement Item)>();
                foreach (var item in schedule.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var asOfDate = ReadDate(item, "asOfDate") ??
                        ReadDate(item, "factorDate") ??
                        ReadDate(item, "date");
                    var factor = ReadDecimal(item, "factor") ??
                        ReadDecimal(item, "currentFactor");
                    if (asOfDate is not null && factor is not null)
                    {
                        typedRows.Add((asOfDate.Value, factor.Value, item));
                    }
                }

                var ordered = typedRows.OrderBy(static row => row.AsOfDate).ToArray();
                for (var i = 0; i < ordered.Length; i++)
                {
                    var row = ordered[i];
                    // The FIRST observation's prior is the original-face baseline of 1.0: factors
                    // are relative to original face, so a schedule opening below one records a
                    // real first paydown (canonical validation does not require an explicit 1.00
                    // baseline row). EVERY in-period observation emits — including unchanged ones
                    // and an explicit 1.00 opening — because each is the period's factor COVERAGE
                    // evidence; dropping one whose factor equals its prior would raise a false
                    // missing-coverage issue when it is the period's only observation. The
                    // paydown generator skips no-principal-moved rows instead of projecting a
                    // zero-change candidate.
                    var priorFactor = i == 0 ? 1.00m : ordered[i - 1].Factor;

                    // The period end is EXCLUSIVE: ResolvePeriod supplies the first day of the
                    // NEXT month, so an inclusive comparison would surface a month-boundary
                    // observation in two adjacent reconciliations as duplicate paydown evidence.
                    if (row.AsOfDate >= periodEnd)
                    {
                        continue;
                    }

                    // Typed rows carry no per-row source; the canonical F# provenance serializes
                    // the asserting provider under sourceSystem, so that vendor identity — not the
                    // generic security-master fallback — is the factor-source lineage the expected
                    // event must record.
                    var typedEntry = new SecurityFactorObservation(
                        definition.SecurityId,
                        row.AsOfDate,
                        priorFactor,
                        row.Factor,
                        ReadString(row.Item, "source")
                            ?? ResolveProvenanceSourceSystem(definition)
                            ?? "security-master",
                        ReadString(row.Item, "evidenceLink") ?? typedRowEvidence,
                        ReadString(definition.Provenance, "sourceContentHash") ?? HashFactorRow(row.Item));

                    if (row.AsOfDate < periodStart)
                    {
                        if (latestPrePeriod is null || typedEntry.AsOfDate > latestPrePeriod.AsOfDate)
                        {
                            latestPrePeriod = typedEntry;
                        }

                        continue;
                    }

                    if (!coveredDates.Add(row.AsOfDate))
                    {
                        continue;
                    }

                    entries.Add(typedEntry);
                }
            }

            // A factor-driven security whose observations ALL predate the period still needs its
            // latest retained row in the request: the coverage classifier can distinguish
            // FACTOR_STALE (evidence needs refreshing) from FACTOR_SCHEDULE_MISSING (no evidence
            // at all) only when it sees that row. The paydown generator filters to in-period rows
            // itself, so the retained observation never projects a paydown — and securities WITH
            // in-period coverage never carry it, keeping paydown evidence period-scoped.
            if (entries.Count == definitionStartCount && latestPrePeriod is not null)
            {
                entries.Add(latestPrePeriod);
            }
        }

        return entries
            .OrderBy(static entry => entry.SecurityId)
            .ThenBy(static entry => entry.AsOfDate)
            .ToArray();
    }

    /// <summary>
    /// True when the record retains a nonempty typed factor schedule in its economic module — the presence signal that makes the security factor-driven for coverage
    /// gating regardless of scalar terms.
    /// </summary>
    private static bool HasTypedFactorSchedule(SecurityEconomicDefinitionRecord definition)
    {
        foreach (var schedule in EnumerateTypedFactorScheduleArrays(definition))
        {
            foreach (var item in schedule.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// The record-level asserting provider: the canonical <c>sourceSystem</c> when present, then
    /// the legacy free-text <c>source</c> key; null when neither names a provider, so callers can
    /// apply their own terminal fallback.
    /// </summary>
    private static string? ResolveProvenanceSourceSystem(SecurityEconomicDefinitionRecord definition)
    {
        var sourceSystem = SecurityMasterProvenanceReader.Read(definition.Provenance).SourceSystem;
        if (!string.Equals(sourceSystem, SecurityMasterProvenanceReader.UnknownSource, StringComparison.OrdinalIgnoreCase))
        {
            return sourceSystem;
        }

        return ReadString(definition.Provenance, "source");
    }

    private static string HashFactorRow(JsonElement item)
        => $"sha256:{Sha256Digest.ComputeUtf8(item.GetRawText())}";

    private static IEnumerable<JsonElement> EnumerateFactorScheduleArrays(SecurityEconomicDefinitionRecord definition)
    {
        if (TryGetArray(definition.EconomicTerms, "factorSchedule", out var rootSchedule))
        {
            yield return rootSchedule;
        }

        var structuredProduct = GetObject(definition.EconomicTerms, "structuredProduct");
        if (TryGetArray(structuredProduct, "factorSchedule", out var structuredSchedule))
        {
            yield return structuredSchedule;
        }
    }

    /// <summary>
    /// The typed {asOfDate, factor} arrays the canonical F# StructuredCredit serializer persists:
    /// in the typed structured-product economic module. Unlike the explicit-prior arrays above, their rows carry no
    /// per-row prior factor.
    /// </summary>
    private static IEnumerable<JsonElement> EnumerateTypedFactorScheduleArrays(SecurityEconomicDefinitionRecord definition)
    {
        var structuredProduct = GetObject(definition.EconomicTerms, "structuredProduct");
        if (TryGetArray(structuredProduct, "factorScheduleEntries", out var entries))
        {
            yield return entries;
        }
    }

    private static (DateOnly PeriodStart, DateOnly PeriodEnd) ResolvePeriod(StrategyRunDetail detail)
    {
        var asOf = detail.Portfolio?.AsOf ?? detail.Ledger?.AsOf ?? detail.Summary.CompletedAt ?? detail.Summary.StartedAt;
        var date = DateOnly.FromDateTime(asOf.UtcDateTime);
        var start = new DateOnly(date.Year, date.Month, 1);
        var end = start.AddMonths(1);
        return (start, end);
    }

    private static string ResolveSymbol(SecurityEconomicDefinitionRecord definition)
    {
        var symbol = definition.Identifiers.FirstOrDefault(static identifier =>
            identifier.Kind == SecurityIdentifierKind.Ticker)?.Value;
        return string.IsNullOrWhiteSpace(symbol)
            ? definition.DisplayName.Trim().ToUpperInvariant()
            : symbol.Trim().ToUpperInvariant();
    }

    /// <summary>
    /// Resolves the accounting-slice instrument class from the classification the record DECLARES,
    /// via <see cref="SecurityAssetClassCatalog.ResolveAccountingInstrumentClass"/>. The declared
    /// names are offered most-specific first — the type name, then the sub-type — with the coarse taxonomy asset class last.
    /// The legacy passthrough is not an independent source of classification authority.
    /// <para>
    /// <see cref="SecurityEconomicDefinitionRecord.AssetFamily"/> is deliberately NOT consulted. It
    /// is a reporting rollup label, not an instrument identity: <c>CashSweep</c> and
    /// <c>StructuredCredit</c> shared the <c>StructuredCash</c> family, so matching on it classified
    /// every cash-sweep vehicle as an asset-backed security, admitted it to the fixed-income slice,
    /// and turned an Info-severity "not in this slice" note into a High-severity
    /// SECURITY_ACCOUNTING_RULE_MISSING break. The families are split now; the classification still
    /// reads only from what the record says it IS.
    /// </para>
    /// <para>
    /// A record naming no covered class falls back to its sub-type (then its taxonomy asset class),
    /// which the event service's own gate rejects as SM_UNSUPPORTED_ACCOUNTING_INSTRUMENT at Info —
    /// the correct outcome for an instrument this first accounting slice does not cover.
    /// </para>
    /// <para>
    /// The sub-type is read through <see cref="ClassificationLabelReader"/>: an event retained before
    /// the label helpers may still carry <c>OtherSubType "x"</c>, which is decoded here rather than
    /// rewritten in the stored event.
    /// </para>
    /// </summary>
    private static string ResolveAccountingAssetClass(SecurityEconomicDefinitionRecord definition)
    {
        var subType = ClassificationLabelReader.NormalizeRequired(definition.SubType);
        return SecurityAssetClassCatalog.ResolveAccountingInstrumentClass(
                   definition.TypeName,
                   subType,
                   definition.AssetClass)
               ?? subType
               ?? definition.AssetClass;
    }

    private static string? NormalizeCouponType(string? couponType)
    {
        if (string.IsNullOrWhiteSpace(couponType))
        {
            return null;
        }

        return couponType.Trim() switch
        {
            "FixedRate" => "Fixed",
            "FloatingRate" => "Floating",
            var value => value
        };
    }

    private static int? ResolvePaymentFrequency(string? frequency)
    {
        if (string.IsNullOrWhiteSpace(frequency))
        {
            return null;
        }

        return frequency.Trim() switch
        {
            "Annual" => 1,
            "SemiAnnual" => 2,
            "Semi-Annual" => 2,
            "Quarterly" => 4,
            "Monthly" => 12,
            "Weekly" => 52,
            "Daily" => 365,
            var value when int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null
        };
    }

    private static JsonElement? GetObject(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(propertyName, out var value) ||
            value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        return value;
    }

    private static bool TryGetArray(JsonElement? element, string propertyName, out JsonElement value)
    {
        if (element is { ValueKind: JsonValueKind.Object } objectElement &&
            objectElement.TryGetProperty(propertyName, out value) &&
            value.ValueKind == JsonValueKind.Array)
        {
            return true;
        }

        value = default;
        return false;
    }

    private static string? ReadString(JsonElement? element, string propertyName)
    {
        if (element is not { ValueKind: JsonValueKind.Object } objectElement ||
            !objectElement.TryGetProperty(propertyName, out var value) ||
            value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return value.GetString();
    }

    private static decimal? ReadDecimal(JsonElement? element, string propertyName)
    {
        if (element is not { ValueKind: JsonValueKind.Object } objectElement ||
            !objectElement.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDecimal(out var parsed) => parsed,
            JsonValueKind.String when decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null
        };
    }

    private static bool? ReadBool(JsonElement? element, string propertyName)
    {
        if (element is not { ValueKind: JsonValueKind.Object } objectElement ||
            !objectElement.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static DateOnly? ReadDate(JsonElement? element, string propertyName)
    {
        var raw = ReadString(element, propertyName);
        return DateOnly.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
    }
}
