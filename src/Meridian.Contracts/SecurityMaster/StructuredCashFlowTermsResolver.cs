using System.Text.Json;

namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// Resolves a security's raw term JSON into <see cref="StructuredCashFlowTerms"/>. This is the single
/// place that knows the vendor key aliases for each economic term and how to walk the three term
/// blobs (asset-specific terms, their nested <c>profileFields</c>, then common terms). Value coercion
/// is delegated to <see cref="SecurityTermReader"/> so the cash-flow and obligation projections share
/// one probing implementation instead of re-deriving fuzzy key lookups at each call site.
/// </summary>
public static class StructuredCashFlowTermsResolver
{
    // Top-level terms are read by role: each class declares which of its schema keys play which
    // role on its catalog descriptor, merged with the shared vendor spellings
    // (SecurityCashFlowTermRoles.Spellings, review D9).

    // Swap-leg reads, keyed by the schema path of the field each reads under Swap ("legs" is the
    // container; "legs.resetSchedule.resetDate" a member of a reset entry). Each list is the declared
    // spellings plus vendor variants, in priority order; SecurityCashFlowTermRoleTests holds every
    // list to the schema's spellings for its path. "legType" is the spelling the F# SwapLeg serializer
    // persists.
    private static readonly Dictionary<string, string[]> LegSpellingsByPath = new(StringComparer.Ordinal)
    {
        ["legs"] = ["legs", "swapLegs", "cashFlowLegs"],
        ["legs.legId"] = ["legId", "id", "name"],
        ["legs.legType"] = ["legType", "rateType", "type"],
        ["legs.currency"] = ["currency"],
        ["legs.direction"] = ["direction", "payReceive", "payOrReceive", "side"],
        ["legs.fixedRate"] = ["fixedRate", "rate", "couponRate"],
        ["legs.index"] = ["index", "indexName", "referenceIndex"],
        ["legs.spreadBps"] = ["spreadBps"],
        ["legs.currentIndexRate"] = ["currentIndexRate", "lastFixing", "currentRate", "indexRate"],
        ["legs.notional"] = ["notional", "notionalAmount", "faceAmount", "principal"],
        ["legs.paymentFrequency"] = ["paymentFrequency", "frequency"],
        ["legs.notionalSchedule"] = ["notionalSchedule", "amortizationSchedule"],
        ["legs.resetSchedule"] = ["resetSchedule", "fixings"],
        ["legs.dayCount"] = ["dayCountConvention", "dayCount", "dayCountBasis"],
        ["legs.exchangesPrincipal"] = ["exchangesPrincipal", "principalExchange", "notionalExchange"],
        ["legs.notionalSchedule.effectiveDate"] = ["effectiveDate", "date"],
        ["legs.notionalSchedule.notional"] = ["notional", "amount"],
        // effectiveDate and indexRate are the schema's declared aliases; they are read last, after
        // the vendor spellings that were already read.
        ["legs.resetSchedule.resetDate"] = ["resetDate", "fixingDate", "date", "effectiveDate"],
        ["legs.resetSchedule.fixingRate"] = ["fixingRate", "fixing", "rate", "indexRate"],
    };

    private static readonly string[] LegContainerAliases = LegSpellingsByPath["legs"];
    private static readonly string[] LegIdAliases = LegSpellingsByPath["legs.legId"];
    private static readonly string[] LegRateKindAliases = LegSpellingsByPath["legs.legType"];
    private static readonly string[] LegCurrencyAliases = LegSpellingsByPath["legs.currency"];
    private static readonly string[] LegDirectionAliases = LegSpellingsByPath["legs.direction"];
    private static readonly string[] LegFixedRateAliases = LegSpellingsByPath["legs.fixedRate"];
    private static readonly string[] LegIndexAliases = LegSpellingsByPath["legs.index"];
    private static readonly string[] LegSpreadBpsAliases = LegSpellingsByPath["legs.spreadBps"];
    private static readonly string[] LegCurrentIndexRateAliases = LegSpellingsByPath["legs.currentIndexRate"];
    private static readonly string[] LegNotionalAliases = LegSpellingsByPath["legs.notional"];
    private static readonly string[] LegPaymentFrequencyAliases = LegSpellingsByPath["legs.paymentFrequency"];
    private static readonly string[] LegNotionalScheduleAliases = LegSpellingsByPath["legs.notionalSchedule"];
    private static readonly string[] LegResetScheduleAliases = LegSpellingsByPath["legs.resetSchedule"];
    private static readonly string[] LegDayCountAliases = LegSpellingsByPath["legs.dayCount"];
    private static readonly string[] LegPrincipalExchangeAliases = LegSpellingsByPath["legs.exchangesPrincipal"];
    private static readonly string[] NotionalStepDateAliases = LegSpellingsByPath["legs.notionalSchedule.effectiveDate"];
    private static readonly string[] NotionalStepAmountAliases = LegSpellingsByPath["legs.notionalSchedule.notional"];
    private static readonly string[] ResetDateAliases = LegSpellingsByPath["legs.resetSchedule.resetDate"];
    private static readonly string[] ResetFixingAliases = LegSpellingsByPath["legs.resetSchedule.fixingRate"];

    /// <summary>The swap-leg schema paths the resolver reads, under <c>Swap</c>.</summary>
    public static IReadOnlyCollection<string> LegSpellingPaths => LegSpellingsByPath.Keys;

    /// <summary>The spellings read for the swap-leg field at <paramref name="path"/>, in priority order.</summary>
    public static IReadOnlyList<string> LegSpellings(string path) => LegSpellingsByPath[path];

    /// <summary>Resolves the typed cash flow terms for <paramref name="security"/>.</summary>
    public static StructuredCashFlowTerms Resolve(SecurityDetailDto security) => Resolve(security, readLegs: true);

    /// <summary>
    /// Resolves the record-level terms and leaves <see cref="StructuredCashFlowTerms.Legs"/> null, for
    /// callers that compare record terms and never project legs. It lets an amendment repair a stored
    /// record whose legs <see cref="Resolve(SecurityDetailDto)"/> refuses.
    /// </summary>
    public static StructuredCashFlowTerms ResolveRecordTerms(SecurityDetailDto security) => Resolve(security, readLegs: false);

    private static StructuredCashFlowTerms Resolve(SecurityDetailDto security, bool readLegs)
    {
        ArgumentNullException.ThrowIfNull(security);

        var assetSpecificTerms = SecurityAssetClassTermsUpgrader.UpgradeForRead(security.AssetClass, security.AssetSpecificTerms);
        var sources = EnumerateTermSources(assetSpecificTerms, security.CommonTerms).ToArray();
        var schedules = SecurityEconomicScheduleParser.Parse(assetSpecificTerms, security.CommonTerms);
        schedules.ThrowIfInvalid();

        var couponKind = ResolveCouponKind(sources);
        var declared = SecurityVersionedTerms.ReadDeclaredScheduleConventions(security.AssetClass, security.AssetSpecificTerms);
        var rateUnit = declared.Block.CouponRateUnit switch
        {
            "Percent" => SecurityCouponRateUnit.Percent,
            "Fraction" => SecurityCouponRateUnit.Fraction,
            _ => SecurityCouponRateUnit.Unspecified
        };

        // A financing trade (repo) declares its start and end dates as its issue and maturity.
        var assetClass = security.AssetClass;
        var descriptor = SecurityAssetClassCatalog.GetOrDefault(assetClass);
        var maturity = SecurityTermReader.ReadDate(sources, Spellings(assetClass, SecurityCashFlowTermRole.Maturity));
        var issue = SecurityTermReader.ReadDate(sources, Spellings(assetClass, SecurityCashFlowTermRole.Issue));
        return new StructuredCashFlowTerms(
            MaturityDate: maturity,
            IssueDate: issue,
            PrincipalFace: SecurityTermReader.ReadDecimal(sources, Spellings(assetClass, SecurityCashFlowTermRole.PrincipalFace)),
            CurrentFactor: SecurityTermReader.ReadDecimal(sources, Spellings(assetClass, SecurityCashFlowTermRole.CurrentFactor)),
            // Discount yield is not a contractual coupon: bills and discount paper pay principal
            // only, and discount accretion belongs to the carrying-value calculation.
            CouponRate: descriptor.PaysNoContractualCoupon
                        || (couponKind == SecurityCouponKind.ZeroCoupon && descriptor.CarriesBondCouponStructure)
                ? 0m
                : SecurityTermReader.ReadDecimal(sources, Spellings(assetClass, SecurityCashFlowTermRole.CouponRate)),
            PaymentFrequency: SecurityTermReader.ReadString(sources, Spellings(assetClass, SecurityCashFlowTermRole.PaymentFrequency)),
            DayCountConvention: SecurityTermReader.ReadString(sources, Spellings(assetClass, SecurityCashFlowTermRole.DayCount)),
            FactorSchedule: schedules.FactorSchedule.Entries,
            Legs: !readLegs ? null
                : ReadLegs(assetClass, sources, issue, maturity) ?? ReadBondFloatingLeg(assetClass, sources, couponKind, rateUnit),
            PrincipalSchedule: schedules.PrincipalSchedule.IsPresent ? schedules.PrincipalSchedule.Entries : null,
            StepCouponSchedule: schedules.StepCouponSchedule.IsPresent ? schedules.StepCouponSchedule.Entries : null,
            InflationIndex: SecurityTermReader.ReadString(sources, Spellings(assetClass, SecurityCashFlowTermRole.InflationIndex)),
            InflationBaseIndexValue: SecurityTermReader.ReadDecimal(sources, Spellings(assetClass, SecurityCashFlowTermRole.InflationBaseIndexValue)),
            InflationIndexRatio: SecurityTermReader.ReadDecimal(sources, Spellings(assetClass, SecurityCashFlowTermRole.InflationIndexRatio)))
        {
            CouponKind = couponKind,
            CouponRateUnit = rateUnit,
            RecordRateUnit = SecurityRecordRateUnit.Read(security.AssetClass, security.AssetSpecificTerms),
            CapRate = SecurityTermReader.ReadDecimal(sources, "capRate"),
            FloorRate = SecurityTermReader.ReadDecimal(sources, "floorRate")
        };
    }

    private static SecurityCouponKind ResolveCouponKind(IReadOnlyList<JsonElement> sources)
    {
        foreach (var source in sources)
        {
            var token = SecurityTermReader.ReadString(source, "couponType", "couponKind");
            if (token is null && SecurityTermReader.TryGetProperty(source, "coupon", out var coupon))
            {
                token = SecurityTermReader.ReadString(coupon, "kind");
            }
            if (token is not null)
            {
                return Enum.TryParse<SecurityCouponKind>(token, ignoreCase: true, out var kind)
                    && Enum.IsDefined(kind) && !int.TryParse(token, out _) ? kind : SecurityCouponKind.Unknown;
            }
        }
        return SecurityCouponKind.Unknown;
    }

    private static IReadOnlyList<StructuredCashFlowLeg>? ReadBondFloatingLeg(
        string assetClass, IReadOnlyList<JsonElement> sources, SecurityCouponKind kind, SecurityCouponRateUnit unit)
    {
        if (kind != SecurityCouponKind.Floating || !SecurityAssetClassCatalog.GetOrDefault(assetClass).CarriesBondCouponStructure)
        {
            return null;
        }

        // An explicitly empty governed fixing schedule asserts no observations. Do not resurrect
        // lower-priority pass-through fixings, which would turn forecasts into observed rates.
        var reader = new SecurityLegScheduleReader();
        StructuredCashFlowResetFixing[] resets = [];
        var hasDeclaredResets = false;
        foreach (var source in sources)
        {
            if (reader.ReadRows(source, LegResetScheduleAliases, string.Empty) is not null)
            {
                reader.ThrowIfInvalid();
                resets = reader.ReadResets(source, string.Empty, LegResetScheduleAliases, ResetDateAliases, ResetFixingAliases);
                reader.ThrowIfInvalid();
                hasDeclaredResets = true;
                break;
            }
        }
        return
        [
            new StructuredCashFlowLeg(
                "bond-coupon", CashFlowLegRateKind.Floating, CashFlowLegDirection.Receive,
                FixedRate: null,
                IndexName: SecurityTermReader.ReadString(sources, "floatingIndex", "floatingRateIndex"),
                SpreadBps: SecurityTermReader.ReadDecimal(sources, "spreadBps", "floatingSpreadBps"),
                CurrentIndexRate: SecurityTermReader.ReadDecimal(sources, LegCurrentIndexRateAliases),
                Notional: SecurityTermReader.ReadDecimal(sources, Spellings(assetClass, SecurityCashFlowTermRole.PrincipalFace)),
                PaymentFrequency: SecurityTermReader.ReadString(sources, Spellings(assetClass, SecurityCashFlowTermRole.PaymentFrequency)),
                DayCountConvention: SecurityTermReader.ReadString(sources, Spellings(assetClass, SecurityCashFlowTermRole.DayCount)),
                ExchangesPrincipal: true,
                ResetSchedule: resets)
            {
                CapRate = SecurityTermReader.ReadDecimal(sources, "capRate"),
                FloorRate = SecurityTermReader.ReadDecimal(sources, "floorRate"),
                RateUnit = unit,
                HasDeclaredResetSchedule = hasDeclaredResets,
                CurrentIndexResetDate = SecurityTermReader.ReadDate(sources, "currentIndexResetDate", "currentIndexRateDate"),
                CurrentIndexRateSource = SecurityTermReader.ReadString(sources, "currentIndexRateSource")
            }
        ];
    }

    private static string[] Spellings(string assetClass, SecurityCashFlowTermRole role)
        => SecurityCashFlowTermRoles.Spellings(assetClass, role);

    // A malformed leg or schedule row refuses the whole read. Skipping one would silently change the
    // swap's economics; the write path has always refused the same rows.
    private static IReadOnlyList<StructuredCashFlowLeg>? ReadLegs(
        string assetClass, IReadOnlyList<JsonElement> sources, DateOnly? issue, DateOnly? maturity)
    {
        // Only a swap is written with the rule that notional steps fall within its life.
        var isSwap = SecurityAssetClassCatalog.GetOrDefault(assetClass).CashFlowBehavior == SecurityCashFlowBehavior.SwapLegs;
        var reader = new SecurityLegScheduleReader();
        foreach (var source in sources)
        {
            foreach (var alias in LegContainerAliases)
            {
                // Only the swap write path defines this member. Elsewhere it can be an unrelated text field.
                if (!isSwap && SecurityTermReader.TryGetProperty(source, alias, out var declared)
                    && declared.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var rows = reader.ReadRows(source, [alias], string.Empty);
                reader.ThrowIfInvalid();
                if (rows is not { Count: > 0 })
                {
                    continue;
                }

                if (isSwap)
                {
                    foreach (var row in rows)
                        reader.CheckSwapBounds(row.Row, row.Path);
                    reader.ThrowIfInvalid();
                }

                // First container that declares rows wins, mirroring alias priority.
                var legs = rows.Select((row, index) => ReadLeg(
                    reader, row.Row, row.Path, index + 1, isSwap ? issue : null, isSwap ? maturity : null)).ToArray();
                reader.ThrowIfInvalid();
                return legs;
            }
        }

        return null;
    }

    private static StructuredCashFlowLeg ReadLeg(
        SecurityLegScheduleReader reader, JsonElement leg, string path, int ordinal, DateOnly? firstStep, DateOnly? lastStep)
    {
        var rateKindToken = SecurityTermReader.ReadString(leg, LegRateKindAliases);
        var directionToken = SecurityTermReader.ReadString(leg, LegDirectionAliases);
        var fixedRate = reader.ReadOptionalDecimal(leg, path, LegFixedRateAliases);
        var indexName = SecurityTermReader.ReadString(leg, LegIndexAliases);

        return new StructuredCashFlowLeg(
            LegId: SecurityTermReader.ReadString(leg, LegIdAliases) ?? $"leg-{ordinal}",
            RateKind: ResolveRateKind(rateKindToken, fixedRate, indexName),
            Direction: ResolveDirection(directionToken) ?? ResolveDirection(rateKindToken),
            FixedRate: fixedRate,
            IndexName: indexName,
            SpreadBps: reader.ReadOptionalDecimal(leg, path, LegSpreadBpsAliases),
            CurrentIndexRate: reader.ReadOptionalDecimal(leg, path, LegCurrentIndexRateAliases),
            Notional: reader.ReadOptionalDecimal(leg, path, LegNotionalAliases, mustBePositive: true),
            PaymentFrequency: SecurityTermReader.ReadString(leg, LegPaymentFrequencyAliases),
            DayCountConvention: SecurityTermReader.ReadString(leg, LegDayCountAliases),
            ExchangesPrincipal: reader.ReadOptionalBoolean(leg, path, LegPrincipalExchangeAliases),
            NotionalSchedule: reader.ReadNotionalSteps(
                leg, path, LegNotionalScheduleAliases, NotionalStepDateAliases, NotionalStepAmountAliases, firstStep, lastStep),
            ResetSchedule: reader.ReadResets(leg, path, LegResetScheduleAliases, ResetDateAliases, ResetFixingAliases))
        {
            Currency = SecurityTermReader.ReadString(leg, LegCurrencyAliases)
        };
    }

    private static CashFlowLegRateKind ResolveRateKind(string? token, decimal? fixedRate, string? indexName)
    {
        if (token is not null)
        {
            var normalized = token.ToUpperInvariant();
            if (normalized.Contains("FLOAT", StringComparison.Ordinal) || normalized.Contains("FLT", StringComparison.Ordinal))
            {
                return CashFlowLegRateKind.Floating;
            }

            if (normalized.Contains("FIX", StringComparison.Ordinal))
            {
                return CashFlowLegRateKind.Fixed;
            }
        }

        if (fixedRate is not null)
        {
            return CashFlowLegRateKind.Fixed;
        }

        return indexName is not null ? CashFlowLegRateKind.Floating : CashFlowLegRateKind.Fixed;
    }

    private static CashFlowLegDirection? ResolveDirection(string? token)
    {
        if (token is null)
        {
            return null;
        }

        var normalized = token.ToUpperInvariant();
        if (normalized.Contains("PAY", StringComparison.Ordinal))
        {
            return CashFlowLegDirection.Pay;
        }

        return normalized.Contains("REC", StringComparison.Ordinal) ? CashFlowLegDirection.Receive : null;
    }

    /// <summary>
    /// Enumerates governed profile fields, outer asset terms, and common terms in authority order.
    /// The asset terms are read at the class's current terms version
    /// (<see cref="SecurityAssetClassTermsUpgrader"/>, ADR-024).
    /// </summary>
    public static IEnumerable<JsonElement> EnumerateTermSources(SecurityDetailDto security)
    {
        ArgumentNullException.ThrowIfNull(security);
        var assetSpecificTerms = SecurityAssetClassTermsUpgrader.UpgradeForRead(security.AssetClass, security.AssetSpecificTerms);
        return EnumerateTermSources(assetSpecificTerms, security.CommonTerms);
    }

    private static IEnumerable<JsonElement> EnumerateTermSources(JsonElement assetSpecificTerms, JsonElement commonTerms)
    {
        // Governed profile fields outrank outer duplicates: profileFields values are schema- and
        // profile-validated on write, while extra outer keys on an envelope are ungoverned
        // pass-through. Probing the outer object first would let an unvalidated outer `maturity`
        // silently shadow the governed one in every projection and conflict comparison.
        if (SecurityTermReader.TryGetProperty(assetSpecificTerms, "profileFields", out var profileFields) &&
            profileFields.ValueKind == JsonValueKind.Object)
        {
            yield return profileFields;
        }

        yield return assetSpecificTerms;
        yield return commonTerms;
    }
}
