using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Integrity;

namespace Meridian.Instruments.FixedIncome;

/// <summary>
/// Joins the reference-term screen to retained quotes: which matching bonds meet yield, spread and
/// duration criteria at one settlement date, and which cannot be judged. Every figure comes from
/// <see cref="IBondWorkflowService"/>; this service selects evidence and compares, and grants no
/// valuation or trading authority.
/// </summary>
/// <remarks>
/// It never picks a provider. A bond with several eligible quotes is evaluated on each of them, and
/// is unranked when they disagree. A failed or cancelled evaluation throws, so a partial population
/// is never mistaken for a complete one.
/// </remarks>
public sealed class BondOpportunityService(IBondScreeningService screening, IBondMarketDataService market,
    IBondWorkflowService bonds, TimeProvider? clock = null) : IBondOpportunityService
{
    public const string ModelVersion = "bond-opportunity-screen-v1";

    /// <summary>Most bonds one evaluation may price.</summary>
    public const int MaximumBonds = 100;

    /// <summary>Most reference scans one evaluation may make; each reads a bounded number of source pages.</summary>
    public const int MaximumScans = 8;

    /// <summary>Most eligible quotes one bond may be evaluated on.</summary>
    public const int MaximumQuotesPerBond = 8;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<BondOpportunityResult> ScreenAsync(string tenantId, BondOpportunityRequest request,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        request = Normalize(request, _clock.GetUtcNow());
        var terms = request.Terms;
        // One instant fixed by the request alone, so the same request can be repeated exactly.
        var dayEnd = new DateTimeOffset(terms.AsOf.ToDateTime(new TimeOnly(23, 59, 59)), TimeSpan.Zero);
        var economicAsOf = dayEnd < terms.KnownAtUtc ? dayEnd : terms.KnownAtUtc;

        var (matched, gaps, limitations) = await MatchTermsAsync(tenantId, terms, ct).ConfigureAwait(false);
        var quotes = (await market.QueryAsync(tenantId, new(Kind: BondMarketObservationKind.Quote,
                ThroughDate: terms.AsOf, KnownAtUtc: terms.KnownAtUtc), ct).ConfigureAwait(false))
            .Where(row => row.Input.SecurityId is not null)
            .ToLookup(row => row.Input.SecurityId!.Value);

        var rows = new List<BondOpportunityRow>(matched.Count);
        foreach (var bond in matched)
        {
            ct.ThrowIfCancellationRequested();
            rows.Add(await EvaluateAsync(bond, quotes[bond.Reference.SecurityId], request, economicAsOf, ct).ConfigureAwait(false));
        }
        ct.ThrowIfCancellationRequested();

        var ranked = Rank(rows, request);
        var coverage = ranked.GroupBy(row => (row.Status, Cause: row.StatusReason
                ?? (row.Status == BondOpportunityStatus.Qualifies ? "Meets every criterion" : "Fails at least one criterion")))
            .Select(group => new BondOpportunityCoverage(group.Key.Status, group.Key.Cause, group.Count()))
            .OrderBy(row => row.Status).ThenByDescending(row => row.Bonds).ThenBy(row => row.Cause, StringComparer.Ordinal).ToArray();
        var result = new BondOpportunityResult(ModelVersion, request, economicAsOf, ranked, coverage, gaps,
            [.. limitations, .. Limitations(request)], string.Empty);
        return result with { ContentSha256 = ContentHash(result) };
    }

    public async Task<BondOpportunityRecheck> RecheckAsync(string tenantId, BondOpportunityStudy study,
        BondOpportunityRecheckRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(study);
        ArgumentNullException.ThrowIfNull(request);
        var retained = study.Result.Request;
        if (request.AsOf < retained.Terms.AsOf || request.KnownAtUtc < retained.Terms.KnownAtUtc)
            throw new ArgumentException("Recheck a study at the same or a later economic date and knowledge cutoff.");
        var result = await ScreenAsync(tenantId, retained with
        {
            Terms = retained.Terms with { AsOf = request.AsOf, KnownAtUtc = request.KnownAtUtc },
            SettlementDate = request.SettlementDate
        }, ct).ConfigureAwait(false);

        var before = study.Result.Rows.ToDictionary(row => row.SecurityId);
        var after = result.Rows.ToDictionary(row => row.SecurityId);
        var joined = new List<BondOpportunityChange>();
        var left = new List<BondOpportunityChange>();
        var unresolved = new List<BondOpportunityChange>();
        foreach (var now in result.Rows)
        {
            var prior = before.GetValueOrDefault(now.SecurityId);
            if (now.Shortlisted && prior is not { Shortlisted: true })
                joined.Add(new(now.SecurityId, now.DisplayName, Explain(prior, now)));
            else if (!now.Shortlisted && prior is { Shortlisted: true })
                (now.Status is BondOpportunityStatus.DoesNotQualify || now.Restrictions.Count > 0 ? left : unresolved)
                    .Add(new(now.SecurityId, now.DisplayName, Explain(prior, now)));
            else if (now.Shortlisted && prior is { Status: BondOpportunityStatus.Qualifies }
                && now.Status != BondOpportunityStatus.Qualifies)
                // A keep-as-unverified screen still lists it, but it is no longer shown to qualify.
                unresolved.Add(new(now.SecurityId, now.DisplayName, Explain(prior, now)));
        }
        foreach (var gone in study.Result.Rows.Where(row => row.Shortlisted && !after.ContainsKey(row.SecurityId)))
        {
            var reasons = result.TermsGaps.Where(gap => gap.SecurityId == gone.SecurityId).Select(gap => gap.Reason)
                .Distinct(StringComparer.Ordinal).ToArray();
            // A recorded gap means its terms could not be checked; silence means they were and no longer match.
            if (reasons.Length > 0)
                unresolved.Add(new(gone.SecurityId, gone.DisplayName, reasons));
            else
                left.Add(new(gone.SecurityId, gone.DisplayName, ["It no longer matches the reference-term filters."]));
        }
        return new(Summarize(study), result, joined, left, unresolved);
    }

    public static BondOpportunityStudySummary Summarize(BondOpportunityStudy study)
        => new(study.StudyId, study.Name, study.SavedAtUtc, study.SavedBy, study.Result.Request.Terms.AsOf,
            study.Result.Rows.Count, study.Result.Rows.Count(row => row.Shortlisted));

    /// <summary>The identity of an evaluation's request, evidence and figures.</summary>
    public static string ContentHash(BondOpportunityResult result)
        => Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(result with { ContentSha256 = string.Empty },
            BondOpportunityJsonContext.Default.BondOpportunityResult));

    private async Task<(IReadOnlyList<BondScreeningRow> Rows, IReadOnlyList<BondScreeningGap> Gaps, IReadOnlyList<string> Limitations)>
        MatchTermsAsync(string tenantId, BondScreeningQuery terms, CancellationToken ct)
    {
        var rows = new List<BondScreeningRow>();
        var gaps = new List<BondScreeningGap>();
        var limitations = new List<string>();
        string? cursor = null;
        for (var scan = 0; scan < MaximumScans; scan++)
        {
            var page = await screening.ScreenAsync(tenantId, terms with { PageSize = MaximumBonds, Cursor = cursor }, ct).ConfigureAwait(false);
            rows.AddRange(page.Rows);
            gaps.AddRange(page.Gaps);
            // Only the reference limitation outlives paging; the scan-budget note is resolved by continuing.
            limitations.AddRange(page.Limitations.Take(1));
            if (rows.Count > MaximumBonds)
                throw new ArgumentException($"More than {MaximumBonds} bonds match these terms. Narrow the maturity, currency, issuer or rating filters; a shortened population is not evaluated.");
            if (page.NextCursor is null)
            {
                // A matched bond's own gaps show on its row; these are the ones that kept a bond out.
                var matched = rows.Select(row => row.Reference.SecurityId).ToHashSet();
                return (rows, gaps.Where(gap => !matched.Contains(gap.SecurityId)).Distinct().ToArray(), limitations.Distinct(StringComparer.Ordinal).ToArray());
            }
            cursor = page.NextCursor;
        }
        throw new ArgumentException("The reference terms could not be searched to the end within one evaluation. Narrow the maturity range; a partial population is not evaluated.");
    }

    private async Task<BondOpportunityRow> EvaluateAsync(BondScreeningRow bond, IEnumerable<BondMarketObservationDto> retained,
        BondOpportunityRequest request, DateTimeOffset economicAsOf, CancellationToken ct)
    {
        var reference = bond.Reference;
        var coupon = reference.CouponStructure?.Kind ?? reference.AccrualConvention?.CouponKind;
        var (eligible, gap) = SelectQuotes(retained.ToArray(), reference.Currency, coupon, request, economicAsOf);
        var readings = new List<BondOpportunityReading>(eligible.Count);
        foreach (var quote in eligible)
        {
            ct.ThrowIfCancellationRequested();
            readings.Add(await ReadAsync(reference, quote, request, economicAsOf, ct).ConfigureAwait(false));
        }

        var (status, reason) = Judge(readings, gap);
        var restrictions = new List<string>();
        if (request.ExcludedIssuers is { Count: > 0 } excluded)
        {
            if (string.IsNullOrWhiteSpace(reference.IssuerName))
                restrictions.Add("Its issuer is not recorded, so the excluded-issuer list cannot be checked.");
            else if (excluded.Contains(reference.IssuerName.Trim(), StringComparer.OrdinalIgnoreCase))
                restrictions.Add($"{reference.IssuerName.Trim()} is on the excluded-issuer list.");
        }
        var shortlisted = restrictions.Count == 0 && (status == BondOpportunityStatus.Qualifies
            || request.MissingData == BondOpportunityMissingData.KeepAsUnverified && status != BondOpportunityStatus.DoesNotQualify);
        return new(reference.SecurityId, reference.DisplayName, reference.PrimaryIdentifier, reference.IssuerName,
            reference.Currency, reference.Lifecycle?.MaturityDate, coupon, reference.Lifecycle?.IsCallable, reference.Version,
            [.. bond.Ratings.Select(row => new BondOpportunityRating(row.Input.RatingAgency!, row.Input.Rating!, row.Input.SourceName, row.Input.EconomicDate))],
            status, reason, shortlisted, restrictions, new(null, null, null, null, null), readings);
    }

    /// <summary>
    /// The latest eligible quote of every provider and category. Quotes that tie on date and time are
    /// all kept: nothing here says which of them is right.
    /// </summary>
    private static (IReadOnlyList<BondMarketObservationDto> Quotes, string? Gap) SelectQuotes(
        BondMarketObservationDto[] retained, string currency, string? coupon, BondOpportunityRequest request, DateTimeOffset economicAsOf)
    {
        if (string.Equals(coupon, "InflationLinked", StringComparison.OrdinalIgnoreCase))
            return ([], "Inflation-linked: a retained quote does not say whether it is real or nominal. Price it in the bond comparison, where you choose");
        if (retained.Length == 0)
            return ([], "No quote is retained by the knowledge cutoff");
        var rule = request.Quotes;
        var remaining = retained.Where(row => rule.ProviderId is null
            || string.Equals(row.Input.ProviderId, rule.ProviderId, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (remaining.Length == 0)
            return ([], "No quote from the named provider");
        remaining = [.. remaining.Where(row => row.Input.Quote is { } quote && rule.Categories.Contains(quote.Category))];
        if (remaining.Length == 0)
            return ([], "No quote of an accepted category");
        remaining = [.. remaining.Where(row => row.Input.Unit == BondMarketValueUnit.PercentOfPar
            && string.Equals(row.Input.Currency, currency, StringComparison.OrdinalIgnoreCase))];
        if (remaining.Length == 0)
            return ([], "No quote as a percent of face in the bond's currency");
        // The workflow refuses a quote whose time is unknown or later than the economic cutoff.
        remaining = [.. remaining.Where(row => QuotedAt(row) is { } at && at <= economicAsOf)];
        if (remaining.Length == 0)
            return ([], "No quote timed at or before the economic cutoff");
        var latest = remaining.GroupBy(row => (Provider: row.Input.ProviderId.ToUpperInvariant(), row.Input.Quote!.Category))
            .SelectMany(group =>
            {
                var newest = group.Max(row => (row.Input.EconomicDate, QuotedAt(row)!.Value));
                return group.Where(row => (row.Input.EconomicDate, QuotedAt(row)!.Value) == newest);
            }).ToArray();
        // Age and expiry are checked after choosing the latest, so an older quote never stands in for it.
        var current = latest.Where(row => request.Terms.AsOf.DayNumber - row.Input.EconomicDate.DayNumber <= rule.MaxAgeDays).ToArray();
        if (current.Length == 0)
            return ([], $"The latest quote is more than {rule.MaxAgeDays} days old");
        current = [.. current.Where(row => row.Input.Quote!.ExpiresAtUtc is not { } expiry || expiry >= economicAsOf)];
        if (current.Length == 0)
            return ([], "The latest quote had expired by the economic cutoff");
        if (current.Length > MaximumQuotesPerBond)
            return ([], $"More than {MaximumQuotesPerBond} eligible quotes; name one provider or fewer categories");
        return ([.. current.OrderBy(row => row.Input.ProviderId, StringComparer.Ordinal).ThenBy(row => row.Input.Quote!.Category)
            .ThenBy(row => row.ObservationId)], null);
    }

    private static DateTimeOffset? QuotedAt(BondMarketObservationDto row)
        => row.Input.Quote?.ObservedAtUtc ?? row.Input.PublishedAtUtc;

    private async Task<BondOpportunityReading> ReadAsync(BondReferenceDto reference, BondMarketObservationDto quote,
        BondOpportunityRequest request, DateTimeOffset economicAsOf, CancellationToken ct)
    {
        var priced = await bonds.CalculateAsync(new(reference.SecurityId,
            new(economicAsOf, request.SettlementDate, request.Terms.KnownAtUtc))
        { QuoteObservationId = quote.ObservationId }, ct).ConfigureAwait(false);
        string? blocked = priced switch
        {
            null => "No bond terms were recorded by the knowledge cutoff",
            { IsBlocked: true } => priced.Issues.First(issue => issue.BlocksCalculation).Reason,
            _ when priced.Context.SecurityVersion != reference.Version =>
                "The screen matched a different version of the bond's terms than was recorded by the knowledge cutoff",
            _ => null
        };
        var metrics = Enum.GetValues<BondOpportunityMetric>()
            .Select(metric => blocked is null ? Measure(metric, priced!, quote, request) : new(metric, null, blocked)).ToArray();
        var criteria = (request.Criteria ?? []).Select(criterion =>
        {
            var metric = metrics.Single(row => row.Metric == criterion.Metric);
            var outcome = metric.Value is not { } value ? BondOpportunityOutcome.Unknown
                : value < criterion.Minimum || value > criterion.Maximum ? BondOpportunityOutcome.NotMet : BondOpportunityOutcome.Met;
            return new BondOpportunityCriterionResult(criterion, outcome, metric.Value, metric.Reason);
        }).ToArray();
        // A definite failure settles the bond even when another figure is missing.
        var overall = criteria.Any(row => row.Outcome == BondOpportunityOutcome.NotMet) ? BondOpportunityOutcome.NotMet
            : blocked is not null || criteria.Any(row => row.Outcome == BondOpportunityOutcome.Unknown) ? BondOpportunityOutcome.Unknown
            : BondOpportunityOutcome.Met;
        return new(quote, QuotedAt(quote)!.Value, blocked is null ? priced!.YieldBasis : null, metrics, criteria, overall,
            priced?.Inputs ?? []);
    }

    private static BondOpportunityMetricValue Measure(BondOpportunityMetric metric, BondWorkflowResult priced,
        BondMarketObservationDto quote, BondOpportunityRequest request)
    {
        switch (metric)
        {
            case BondOpportunityMetric.Yield:
                return new(metric, priced.Yield, priced.Yield is null ? YieldGap(priced) : null);
            case BondOpportunityMetric.YieldToWorst:
                return new(metric, priced.YieldToWorst, priced.YieldToWorst is null ? WorstGap(priced) : null);
            case BondOpportunityMetric.YieldOverFunding:
                if (request.Funding is not { } funding)
                    return new(metric, null, "No funding rate was given");
                if (!string.Equals(funding.Currency, priced.Currency, StringComparison.OrdinalIgnoreCase))
                    return new(metric, null, $"The funding rate is in {funding.Currency}; nothing is converted");
                return priced.YieldToWorst is { } worst
                    ? new(metric, worst - funding.AnnualEffectiveRate) : new(metric, null, WorstGap(priced));
            case BondOpportunityMetric.SpreadToCurve:
                return new(metric, priced.CalibratedSpread, priced.CalibratedSpread is null
                    ? Issue(priced, "SettlementAdjustment", "Valuation") ?? "No spread could be calibrated to the quote" : null);
            case BondOpportunityMetric.Duration:
                return new(metric, priced.Duration, priced.Duration is null
                    ? Issue(priced, "Valuation") ?? "Duration is not defined for this value" : null);
            default:
                return quote.Input.Quote!.PriceBasis == BondQuotePriceBasis.Clean
                    ? new(metric, quote.Input.Value) : new(metric, null, "The provider quoted a dirty price");
        }
    }

    private static string YieldGap(BondWorkflowResult priced)
        => priced.QuoteSettlementDate is { } quoted && quoted != priced.Context.SettlementDate && priced.CalibratedSpread is null
            ? $"The quote settles {Date(quoted)}; moving it to {Date(priced.Context.SettlementDate!.Value)} needs a retained discount curve"
            : Issue(priced, "Yield") ?? "A unique yield could not be established";

    private static string WorstGap(BondWorkflowResult priced)
    {
        if (priced.Yield is null)
            return YieldGap(priced);
        if (Issue(priced, "YieldToWorst") is { } issue)
            return issue;
        return priced.ExerciseScenarios.FirstOrDefault(row => row.Kind == "Call" && row.Yield is null) is { } call
            ? $"The {Date(call.ExerciseDate)} call has no established yield ({call.Issue})"
            : "A call yield could not be established";
    }

    private static string? Issue(BondWorkflowResult priced, params string[] operations)
        => operations.Select(operation => priced.Issues.FirstOrDefault(issue => issue.Operation == operation)?.Reason)
            .FirstOrDefault(reason => reason is not null);

    private static (BondOpportunityStatus Status, string? Reason) Judge(IReadOnlyList<BondOpportunityReading> readings, string? gap)
    {
        if (readings.Count == 0)
            return (BondOpportunityStatus.NotPriced, gap);
        if (readings.All(row => row.Outcome == BondOpportunityOutcome.Met))
            return (BondOpportunityStatus.Qualifies, null);
        if (readings.All(row => row.Outcome == BondOpportunityOutcome.NotMet))
            return (BondOpportunityStatus.DoesNotQualify, null);
        if (readings.Any(row => row.Outcome == BondOpportunityOutcome.Met) && readings.Any(row => row.Outcome == BondOpportunityOutcome.NotMet))
            return (BondOpportunityStatus.DependsOnQuote, "It meets the criteria on one retained quote and fails on another");
        var open = readings.First(row => row.Outcome == BondOpportunityOutcome.Unknown);
        var missing = open.Criteria.FirstOrDefault(row => row.Outcome == BondOpportunityOutcome.Unknown);
        return (BondOpportunityStatus.Incomplete, missing is null
            ? open.Metrics.First(row => row.Reason is not null).Reason
            : $"{Name(missing.Criterion.Metric)}: {missing.Reason}");
    }

    private static BondOpportunityRow[] Rank(IReadOnlyList<BondOpportunityRow> rows, BondOpportunityRequest request)
    {
        var candidates = rows.Select(row => (Row: row, Rank: RankInput(row, request.RankBy))).ToArray();
        return [.. candidates.Select(candidate =>
            {
                var (row, rank) = candidate;
                if (rank.Value is not { } value)
                    return row with { Rank = rank };
                var peers = candidates.Where(peer => peer.Rank.Group == rank.Group && peer.Rank.Value is not null)
                    .Select(peer => peer.Rank.Value!.Value).ToArray();
                var better = peers.Count(peer => request.Order == BondOpportunityOrder.HighestFirst ? peer > value : peer < value);
                return row with { Rank = rank with { Position = better + 1, OutOf = peers.Length } };
            })
            .OrderByDescending(row => row.Shortlisted).ThenBy(row => row.Rank.Position is null)
            .ThenBy(row => row.Rank.Group, StringComparer.Ordinal).ThenBy(row => row.Rank.Position)
            .ThenBy(row => row.Status).ThenBy(row => row.DisplayName, StringComparer.Ordinal).ThenBy(row => row.SecurityId)];
    }

    private static BondOpportunityRank RankInput(BondOpportunityRow row, BondOpportunityMetric rankBy)
    {
        if (!row.Shortlisted)
            return new(null, null, null, null, "Not on the shortlist");
        if (row.Status != BondOpportunityStatus.Qualifies)
            return new(null, null, null, null, "Kept as unverified, so it is not ordered against verified bonds");
        var values = row.Readings.Select(reading => reading.Metrics.Single(metric => metric.Metric == rankBy)).ToArray();
        if (values.FirstOrDefault(value => value.Value is null) is { } missing)
            return new(null, null, null, null, $"{Name(rankBy)}: {missing.Reason}");
        if (values.Select(value => value.Value).Distinct().Count() > 1)
            return new(null, null, null, null, $"{values.Length} retained quotes give different values; name one provider to order it");
        // Forecast coupons rest on a projected index, so their yields are a different kind of number.
        var basis = row.Readings[0].YieldBasis == "AnnualEffective" ? "contractual cash flows" : "forecast cash flows";
        return new($"{row.Currency} · {basis}", null, null, values[0].Value, null);
    }

    private static IReadOnlyList<string> Explain(BondOpportunityRow? prior, BondOpportunityRow now)
    {
        if (prior is null)
            return ["It did not match the reference-term filters when the study was retained."];
        var reasons = new List<string>();
        foreach (var added in now.Restrictions.Except(prior.Restrictions, StringComparer.Ordinal))
            reasons.Add("Now restricted: " + added);
        foreach (var lifted in prior.Restrictions.Except(now.Restrictions, StringComparer.Ordinal))
            reasons.Add("No longer restricted: " + lifted);
        if (prior.Status == BondOpportunityStatus.NotPriced)
            reasons.Add($"It had no usable quote before ({prior.StatusReason}).");
        if (now.Status == BondOpportunityStatus.NotPriced)
            reasons.Add($"It has no usable quote now ({now.StatusReason}).");
        foreach (var reading in now.Readings)
        {
            var before = prior.Readings.FirstOrDefault(row => SameSource(row, reading));
            if (before is null)
            {
                if (prior.Readings.Count > 0)
                    reasons.Add($"New source: {Source(reading)}.");
                foreach (var outcome in reading.Criteria)
                    reasons.Add($"{Name(outcome.Criterion.Metric)}: {Word(outcome)} on {Source(reading)}.");
                continue;
            }
            foreach (var outcome in reading.Criteria)
            {
                var was = before.Criteria.Single(row => row.Criterion == outcome.Criterion);
                if (was.Outcome != outcome.Outcome)
                    reasons.Add($"{Name(outcome.Criterion.Metric)}: {Word(was)} → {Word(outcome)}. Before: {Source(before)}. Now: {Source(reading)}.");
            }
        }
        foreach (var gone in prior.Readings.Where(row => now.Readings.Count > 0 && !now.Readings.Any(reading => SameSource(row, reading))))
            reasons.Add($"No longer eligible: {Source(gone)}.");
        if (prior.TermsVersion != now.TermsVersion)
            reasons.Add($"Its terms changed from version {prior.TermsVersion} to {now.TermsVersion}.");
        if (reasons.Count == 0)
            reasons.Add($"{prior.Status} → {now.Status}{(now.StatusReason is { } cause ? $" ({cause})" : string.Empty)}.");
        return reasons;

        static bool SameSource(BondOpportunityReading left, BondOpportunityReading right)
            => string.Equals(left.Quote.Input.ProviderId, right.Quote.Input.ProviderId, StringComparison.OrdinalIgnoreCase)
                && left.Quote.Input.Quote!.Category == right.Quote.Input.Quote!.Category;
        static string Source(BondOpportunityReading reading)
            => $"{reading.Quote.Input.SourceName} {Number(reading.Quote.Input.Value)} on {Date(reading.Quote.Input.EconomicDate)}";
        static string Word(BondOpportunityCriterionResult row) => row.Outcome switch
        {
            BondOpportunityOutcome.Met => $"met at {Show(row.Criterion.Metric, row.Value)}",
            BondOpportunityOutcome.NotMet => $"not met at {Show(row.Criterion.Metric, row.Value)}",
            _ => $"unknown ({row.Reason})"
        };
    }

    private static string Name(BondOpportunityMetric metric) => metric switch
    {
        BondOpportunityMetric.Yield => "Yield to maturity",
        BondOpportunityMetric.YieldToWorst => "Yield to worst",
        BondOpportunityMetric.YieldOverFunding => "Yield over funding",
        BondOpportunityMetric.SpreadToCurve => "Spread to curve",
        BondOpportunityMetric.Duration => "Duration",
        _ => "Quoted clean price"
    };

    private static string Show(BondOpportunityMetric metric, decimal? value)
        => metric is BondOpportunityMetric.Duration ? value?.ToString("0.00", CultureInfo.InvariantCulture) + " years"
            : metric is BondOpportunityMetric.QuotedCleanPrice ? Number(value)
            : (value * 100m)?.ToString("0.000", CultureInfo.InvariantCulture) + "%";

    private static string Number(decimal? value) => value?.ToString("0.######", CultureInfo.InvariantCulture) ?? "unavailable";
    private static string Date(DateOnly value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static IEnumerable<string> Limitations(BondOpportunityRequest request)
    {
        yield return "Bonds are matched on current retained references, not on a historical investable universe.";
        yield return "A retained quote is evidence of a price, not an executable offer. Size, fees, tax and transaction costs are not included.";
        yield return "Order is by one figure within one currency and cash-flow basis. It is not a recommendation, and credit quality is not part of it.";
        if (request.Funding is not null)
            yield return "Yield over funding subtracts your own rate from yield to worst. It ignores haircuts, margin, funding term and rate resets.";
    }

    private static BondOpportunityRequest Normalize(BondOpportunityRequest request, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Terms is null || request.Terms.Cursor is not null)
            throw new ArgumentException("Give the reference-term filters without a paging cursor.");
        var terms = BondScreeningService.ValidateCriteria(request.Terms with { PageSize = MaximumBonds }, now);
        if (DateOnly.FromDateTime(terms.KnownAtUtc.UtcDateTime) < terms.AsOf)
            throw new ArgumentException("The knowledge cutoff must fall on or after the economic date.");
        if (request.SettlementDate < terms.AsOf || request.SettlementDate.DayNumber - terms.AsOf.DayNumber > 31)
            throw new ArgumentException("Settlement must be on or up to 31 days after the economic date.");
        if (request.Quotes?.Categories is not { Count: > 0 } categories || categories.Any(row => !Enum.IsDefined(row))
            || request.Quotes.MaxAgeDays is < 0 or > 366)
            throw new ArgumentException("Choose at least one quote category and a quote age limit from 0 to 366 days.");
        if (!Enum.IsDefined(request.RankBy) || !Enum.IsDefined(request.Order) || !Enum.IsDefined(request.MissingData))
            throw new ArgumentException("The ordering or missing-data choice is not supported.");
        var criteria = request.Criteria ?? [];
        if (criteria.Any(row => row is null || !Enum.IsDefined(row.Metric) || row.Minimum is null && row.Maximum is null || row.Minimum > row.Maximum)
            || criteria.Select(row => row.Metric).Distinct().Count() != criteria.Count)
            throw new ArgumentException("Each criterion needs a minimum or maximum in order, and each figure may be used once.");
        var funding = request.Funding;
        if (funding is not null)
        {
            var currency = funding.Currency?.Trim().ToUpperInvariant();
            if (currency is not { Length: 3 } || !currency.All(char.IsAsciiLetterUpper) || funding.AnnualEffectiveRate is <= -1m or > 1m)
                throw new ArgumentException("A funding rate needs a three-letter currency and an annual effective fraction above -1 and up to 1.");
            funding = funding with { Currency = currency };
        }
        else if (request.RankBy == BondOpportunityMetric.YieldOverFunding || criteria.Any(row => row.Metric == BondOpportunityMetric.YieldOverFunding))
            throw new ArgumentException("Yield over funding needs a funding rate.");
        var excluded = (request.ExcludedIssuers ?? []).Where(row => !string.IsNullOrWhiteSpace(row)).Select(row => row.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        if (excluded.Length > 100 || excluded.Any(row => row.Length > 200) || request.Quotes.ProviderId?.Length > 100)
            throw new ArgumentException("List at most 100 excluded issuers, with names of at most 200 characters.");
        return request with
        {
            Terms = terms,
            Quotes = new([.. categories.Distinct().Order()], request.Quotes.MaxAgeDays,
                string.IsNullOrWhiteSpace(request.Quotes.ProviderId) ? null : request.Quotes.ProviderId.Trim().ToLowerInvariant()),
            Criteria = [.. criteria.OrderBy(row => row.Metric)],
            Funding = funding,
            ExcludedIssuers = excluded.Length == 0 ? null : excluded
        };
    }
}
