using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Meridian.Contracts.Banking;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Http;

namespace Meridian.Ui.Shared.Services;

public enum ThresholdSeverity
{
    Normal,
    EarlyWarning,
    HardBreach
}

public sealed record ExposureSnapshot(
    DateTimeOffset AsOf,
    string Counterparty,
    decimal NetExposure,
    decimal GrossExposure,
    IReadOnlyList<ProductExposure> ProductDecomposition,
    decimal CollateralBalance,
    decimal HaircutAdjustedCollateral,
    decimal RequiredCollateral,
    decimal CollateralCoverageRatio,
    decimal InitialMargin = 0m,
    decimal VariationMargin = 0m,
    string? Currency = null);

public sealed record ProductExposure(string ProductType, decimal NetExposure, decimal GrossExposure);

public sealed record MarginRequirement(string Counterparty, decimal RequiredCollateral, decimal InitialMargin, decimal VariationMargin);

public sealed record HaircutRule(string Counterparty, string CollateralType, decimal HaircutPercent);

public sealed record CollateralCall(string Counterparty, decimal Amount, string Reason, DateTimeOffset CreatedAt);

/// <summary>
/// A coverage ratio below a policy level. The ratio and the two levels are dimensionless; the money
/// that explains the ratio is carried beside it (<paramref name="RequiredCollateral"/> and
/// <paramref name="HaircutAdjustedCollateral"/>, both in <paramref name="Currency"/>) so a consumer
/// never has to present a ratio as an amount.
/// </summary>
public sealed record ThresholdBreach(
    string Counterparty,
    ThresholdSeverity Severity,
    decimal CoverageRatio,
    decimal EarlyWarningLevel,
    decimal HardBreachLevel,
    string Message,
    decimal RequiredCollateral = 0m,
    decimal HaircutAdjustedCollateral = 0m,
    string? Currency = null);

public sealed record CounterpartyThresholdPolicy(string Counterparty, decimal EarlyWarningCoverageRatio, decimal HardBreachCoverageRatio);

/// <summary>
/// One position within a collateral observation.
/// <para>
/// <paramref name="ChunkId"/> is optional and exists to settle a question the other fields cannot: an
/// observation with more rows than the ingest route accepts in a single request arrives in pieces, and
/// a second request at the same <c>AsOf</c> is then either another piece or a retry of one already
/// sent. Naming the piece makes that decidable -- a chunk redelivered under the same name replaces
/// itself, a chunk under a new name is added -- so two genuinely identical positions in different
/// chunks both survive. Producers that do not split observations can leave it null and get the
/// best-effort matching described on <see cref="CollateralIngestionBuffer"/>.
/// </para>
/// <para>
/// <paramref name="Currency"/> is the currency every amount on the row is stated in. It is part of
/// the exposure's identity: a counterparty's EUR and USD rows are two exposures with two coverage
/// ratios, never one sum. Rows that omit it form their own unspecified group, which keeps a
/// producer that predates the field reading exactly as before and keeps its amounts out of any
/// group whose currency is known.
/// </para>
/// </summary>
public sealed record CollateralInputRow(
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTimeOffset AsOf,
    string Counterparty,
    string ProductType,
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never), JsonConverter(typeof(ExactTreasuryNumberConverter))] decimal PositionNotional,
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never), JsonConverter(typeof(ExactTreasuryNumberConverter))] decimal MarkToMarket,
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never), JsonConverter(typeof(ExactTreasuryNumberConverter))] decimal CollateralBalance,
    string CollateralType,
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never), JsonConverter(typeof(ExactTreasuryNumberConverter))] decimal InitialMargin,
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never), JsonConverter(typeof(ExactTreasuryNumberConverter))] decimal VariationMargin,
    string? ChunkId = null,
    string? Currency = null);

/// <summary>
/// Builds collateral exposure snapshots and evaluates counterparty thresholds using configured haircuts.
/// </summary>
public sealed class CollateralExposureService
{
    private readonly ConcurrentDictionary<string, CounterpartyThresholdPolicy> _policies = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(string Counterparty, string CollateralType), HaircutRule> _haircuts = new();

    public CollateralExposureService()
    {
        UpsertThresholdPolicy(new CounterpartyThresholdPolicy("default", 1.10m, 1.00m));
        UpsertHaircutRule(new HaircutRule("default", "cash", 0m));
    }

    public void UpsertThresholdPolicy(CounterpartyThresholdPolicy policy)
        => _policies[Normalize(policy.Counterparty)] = policy;

    /// <summary>
    /// The comparable form of an identity field: padding removed, case preserved so the value stays
    /// usable as the reported name.
    /// <para>
    /// Trimming is not cosmetic. Every key this service resolves by -- the exposure grouping, the
    /// threshold policy, the haircut rule, and the ingestion buffer's exposure identity -- compares
    /// case-insensitively but not whitespace-insensitively. A producer that pads one delivery and
    /// not the next therefore splits one counterparty into two exposures, each carrying half the
    /// position, each measured against the default policy and a missed haircut rule, and neither
    /// showing the desk its real coverage. Padding also survives a restatement, so the split half
    /// is never replaced and keeps its stale reading until eviction.
    /// </para>
    /// </summary>
    internal static string Normalize(string? value) => (value ?? string.Empty).Trim();

    // Keyed by compared fields for the same reason the ingestion buffer is: a counterparty or
    // collateral type containing the delimiter would otherwise collide with a different pair and
    // resolve the wrong haircut against real collateral.
    public void UpsertHaircutRule(HaircutRule rule)
        => _haircuts[HaircutKey(rule.Counterparty, rule.CollateralType)] = rule;

    public IReadOnlyList<ExposureSnapshot> BuildSnapshots(IReadOnlyList<CollateralInputRow> rows)
    {
        // Counterparty and currency together. Adding a EUR mark to a USD mark, or measuring EUR
        // collateral against a USD requirement, produces a coverage ratio that describes nothing.
        return rows.GroupBy(r => (Counterparty: Normalize(r.Counterparty).ToUpperInvariant(), Currency: NormalizeCurrency(r.Currency)))
            .Select(group =>
            {
                var counterparty = Normalize(group.First().Counterparty);
                var asOf = group.Max(x => x.AsOf);
                var net = group.Sum(x => x.MarkToMarket);
                var gross = group.Sum(x => Math.Abs(x.MarkToMarket));
                var collateralBalance = group.Sum(x => x.CollateralBalance);
                var initialMargin = group.Sum(x => Math.Abs(x.InitialMargin));
                var variationMargin = group.Sum(x => Math.Abs(x.VariationMargin));
                var required = initialMargin + variationMargin;
                var haircutAdjusted = group.Sum(x => x.CollateralBalance * (1m - ResolveHaircut(counterparty, x.CollateralType)));
                var byProduct = group.GroupBy(x => Normalize(x.ProductType), StringComparer.OrdinalIgnoreCase)
                    .Select(pg => new ProductExposure(pg.Key, pg.Sum(x => x.MarkToMarket), pg.Sum(x => Math.Abs(x.MarkToMarket))))
                    .OrderByDescending(p => p.GrossExposure)
                    .ToArray();
                var ratio = ResolveCoverageRatio(haircutAdjusted, required);
                return new ExposureSnapshot(asOf, counterparty, net, gross, byProduct, collateralBalance, haircutAdjusted, required, ratio, initialMargin, variationMargin, group.Key.Currency);
            })
            // Within one currency the larger exposure first; across currencies the amounts are not
            // comparable, so currencies are simply kept together.
            .OrderBy(x => x.Currency ?? string.Empty, StringComparer.Ordinal)
            .ThenByDescending(x => x.GrossExposure)
            .ToArray();
    }

    /// <summary>
    /// The comparable form of a row's currency: trimmed and upper-cased, or <c>null</c> when the
    /// producer did not state one.
    /// </summary>
    internal static string? NormalizeCurrency(string? currency)
        => string.IsNullOrWhiteSpace(currency) ? null : currency.Trim().ToUpperInvariant();

    /// <summary>
    /// Collateral coverage, saturating at <see cref="MaxReportedCoverageRatio"/> instead of dividing
    /// without bound.
    /// <para>
    /// The quotient is the one place in <see cref="BuildSnapshots"/> that the ingest value cap cannot
    /// bound: a requirement small enough relative to posted collateral drives it past
    /// <see cref="decimal.MaxValue"/> and throws, and because the ingestion buffer is non-consuming
    /// the row that caused it stays current and takes the tenant's exposure read down with it on
    /// every later request.
    /// </para>
    /// <para>
    /// Saturating loses nothing: the ratio is only ever compared against coverage thresholds near
    /// 1.0, so every value above the ceiling classifies identically -- which is why the
    /// no-requirement case already reports the same number. The comparison is written as a product
    /// rather than a quotient because the multiplication is bounded by the ingest cap and the
    /// buffer's row cap, and the division is not.
    /// </para>
    /// </summary>
    private static decimal ResolveCoverageRatio(decimal haircutAdjusted, decimal required)
    {
        if (required <= 0m)
        {
            return MaxReportedCoverageRatio;
        }

        // Both directions. Negative haircut-adjusted collateral against a negligible requirement drives
        // the quotient past decimal's range just as the positive case does, and the sign is not a
        // reason to leave one half of the guard off: a negative coverage ratio is collateral posted
        // against the desk, which every threshold already classifies as a hard breach, so the floor
        // loses no more than the ceiling does.
        var ceiling = required * MaxReportedCoverageRatio;
        if (haircutAdjusted >= ceiling)
        {
            return MaxReportedCoverageRatio;
        }

        return haircutAdjusted <= -ceiling
            ? -MaxReportedCoverageRatio
            : haircutAdjusted / required;
    }

    /// <summary>
    /// The coverage figure reported for an exposure whose requirement is zero or negligible against
    /// the collateral posted. Retained at the value the zero-requirement case has always used, so
    /// the ceiling does not change how any existing threshold classifies.
    /// </summary>
    private const decimal MaxReportedCoverageRatio = 999m;

    public IReadOnlyList<ThresholdBreach> EvaluateBreaches(IReadOnlyList<ExposureSnapshot> snapshots)
    {
        var results = new List<ThresholdBreach>();
        foreach (var snapshot in snapshots)
        {
            var policy = ResolvePolicy(snapshot.Counterparty);
            var severity = snapshot.CollateralCoverageRatio < policy.HardBreachCoverageRatio
                ? ThresholdSeverity.HardBreach
                : snapshot.CollateralCoverageRatio < policy.EarlyWarningCoverageRatio
                    ? ThresholdSeverity.EarlyWarning
                    : ThresholdSeverity.Normal;
            if (severity == ThresholdSeverity.Normal)
            {
                continue;
            }

            var message = severity == ThresholdSeverity.HardBreach
                ? "Collateral coverage is below hard-breach threshold."
                : "Collateral coverage is below early-warning threshold.";
            results.Add(new ThresholdBreach(
                snapshot.Counterparty,
                severity,
                snapshot.CollateralCoverageRatio,
                policy.EarlyWarningCoverageRatio,
                policy.HardBreachCoverageRatio,
                message,
                snapshot.RequiredCollateral,
                snapshot.HaircutAdjustedCollateral,
                snapshot.Currency));
        }

        return results;
    }

    private CounterpartyThresholdPolicy ResolvePolicy(string counterparty)
        => _policies.TryGetValue(Normalize(counterparty), out var policy) ? policy : _policies["default"];

    private decimal ResolveHaircut(string counterparty, string collateralType)
    {
        if (_haircuts.TryGetValue(HaircutKey(counterparty, collateralType), out var specific))
        {
            return specific.HaircutPercent;
        }

        return _haircuts.TryGetValue(HaircutKey("default", collateralType), out var @default)
            ? @default.HaircutPercent
            : 0m;
    }

    private static (string Counterparty, string CollateralType) HaircutKey(string? counterparty, string? collateralType)
        => (Normalize(counterparty).ToLowerInvariant(), Normalize(collateralType).ToLowerInvariant());
}

/// <summary>
/// Holds the current collateral picture: one row per distinct exposure, replaced when a producer
/// reports that exposure again.
///
/// <para><b>Why current state and not a log.</b> <see cref="CollateralExposureService.BuildSnapshots"/>
/// sums mark-to-market, collateral balance, and margin across every row it is handed. That is correct
/// for a set of simultaneous positions and wrong for a history of observations: a producer posting
/// periodic refreshes for the same exposure would have its numbers added together, so two identical
/// refreshes reported twice the exposure and the figure kept climbing until eviction happened to
/// change it. Reads used to drain the buffer, which hid this; once reads stopped consuming, the
/// retained history became the reported total.</para>
///
/// <para><b>Exposure identity</b> is counterparty, product type, collateral type and currency — the
/// fields <c>BuildSnapshots</c> groups and resolves haircuts by. A delivery replaces every buffered
/// row whose identity it restates and keeps the rest, so a producer may refresh one counterparty
/// without erasing the others.</para>
///
/// <para><b>Simultaneous positions are never collapsed.</b> Rows sharing an identity <em>and</em> an
/// <c>AsOf</c> are two positions observed at one moment and are summed. Rows sharing an identity at
/// different times are a restatement and a straggler, and only the newest observation survives —
/// whether the straggler arrives in a later delivery or in the same one. That is why the API takes a
/// batch: calling it once per row would make a delivery overwrite itself and silently under-report.</para>
///
/// <para><b>An observation may arrive in pieces.</b> The ingest route caps a single request, so an
/// observation with more rows than that cap has to be split across requests. A later delivery at the
/// same <c>AsOf</c> therefore continues the observation already held rather than replacing it, and
/// a producer that names the piece it is sending (<see cref="CollateralInputRow.ChunkId"/>) has that
/// chunk replaced exactly, so two identical positions in different chunks both survive. Without a
/// chunk id the incoming rows are matched by count against what is held, which keeps a redelivered
/// chunk from double-counting at the cost of reading an identical position in a later chunk as one.
/// Only a strictly newer <c>AsOf</c> replaces the observation.</para>
///
/// <para><b>State is partitioned by tenant scope.</b> The buffer is a process-wide singleton, so
/// without a scope key one tenant's ingest would appear in another's exposure and a same-identity
/// restatement from either would overwrite the other's current reading. The scope is resolved
/// server-side from the request, never from the payload. A deployment with no tenancy resolves one
/// empty scope and behaves exactly as before.</para>
/// </summary>
/// <summary>
/// The tenant partition a collateral reading belongs to, resolved server-side from the request rather
/// than taken from the payload. An unscoped deployment resolves a single empty scope.
/// </summary>
public readonly record struct CollateralTenantScope(string TenantId, string CompanyId)
{
    public static readonly CollateralTenantScope Unscoped = new(string.Empty, string.Empty);

    public static CollateralTenantScope For(string? tenantId, string? companyId)
        => new(Fold(tenantId), Fold(companyId));

    /// <summary>
    /// Resolves the scope from the request, mirroring <see cref="WorkstationWorkflowReadScope.ForRequest"/>.
    /// The tenant comes from what the server resolved for the caller, never from the ingest payload --
    /// a payload-supplied tenant would let a producer write into another tenant's exposure.
    /// </summary>
    public static CollateralTenantScope ForRequest(HttpContext context)
    {
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        return For(tenant.TenantId, tenant.CompanyId);
    }

    private static string Fold(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant();
}

/// <summary>
/// What the buffer did with one delivery.
/// </summary>
public enum CollateralIngestOutcome
{
    /// <summary>Every row the delivery carried is retained, and older observations were evicted to fit.</summary>
    Retained,

    /// <summary>
    /// The delivery would have left one observation — a single identity at a single <c>AsOf</c> —
    /// holding more rows than the whole retention window. Nothing from the delivery was retained and
    /// what was already held is unchanged, because such an observation is evicted whole and would
    /// take every row it owns with it.
    /// </summary>
    ObservationExceedsWindow
}

/// <summary>
/// Buffers bounded collateral input batches separately for each tenant and company scope.
/// </summary>
public sealed class CollateralIngestionBuffer
{
    /// <summary>
    /// How many rows one tenant's buffer retains. Public because the ingest route quotes it when it
    /// refuses an observation for exceeding it, and a message naming a different number than the rule
    /// enforces would send the producer looking for the wrong thing.
    /// </summary>
    public const int MaxBufferedRows = 20_000;
    private readonly Lock _gate = new();
    private readonly Dictionary<CollateralTenantScope, List<CollateralInputRow>> _byScope = [];

    /// <summary>
    /// Rows currently held for one tenant scope. Scoped rather than global because a count spanning
    /// tenants would be a number no operator can act on.
    /// </summary>
    public int BufferedCount(CollateralTenantScope scope)
    {
        lock (_gate)
        {
            return _byScope.TryGetValue(scope, out var rows) ? rows.Count : 0;
        }
    }

    /// <summary>
    /// Applies one delivery: rows restating a buffered exposure replace it, the rest are added.
    /// <para>
    /// The row cap remains as a backstop against a producer that invents unbounded identities;
    /// steady state is the number of distinct exposures, not the number of messages. Ingestion does
    /// not refuse for being at capacity — refusing past capacity would freeze exposure at whatever a
    /// deployment saw first, and with non-consuming reads nothing would ever drain it. Eviction of
    /// older observations is what makes room.
    /// </para>
    /// <para>
    /// It does refuse one thing, because eviction cannot absorb it: a single observation larger than
    /// the whole window. Observations are evicted whole, so one that cannot fit makes itself the
    /// eviction candidate and takes every row it owns with it — a counterparty disappearing from the
    /// exposure read while every request that built it was acknowledged. The delivery that would
    /// cross that line is refused instead, leaving what is already held untouched, so the producer
    /// learns at the point the observation outgrew the window rather than discovering the
    /// counterparty missing later.
    /// </para>
    /// </summary>
    public CollateralIngestOutcome IngestBatch(CollateralTenantScope scope, IReadOnlyList<CollateralInputRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            return CollateralIngestOutcome.Retained;
        }

        // Arrival order is not observation order -- a delayed retry can land after a newer refresh --
        // so the winner is decided by AsOf, not by which delivery arrived last. Without this a stale
        // redelivery would reinstate old exposure and regress coverage and breach state.
        var offered = new Dictionary<ExposureIdentity, DateTimeOffset>();
        foreach (var row in rows)
        {
            var key = ExposureKey(row);
            if (!offered.TryGetValue(key, out var seen) || row.AsOf > seen)
            {
                offered[key] = row.AsOf;
            }
        }

        lock (_gate)
        {
            if (!_byScope.TryGetValue(scope, out var retained))
            {
                retained = [];
                _byScope[scope] = retained;
            }

            // Applied to a copy so the delivery is all-or-nothing. Whether an observation outgrows the
            // window is only knowable after the merge -- a delivery of a thousand rows may add a
            // thousand, or none at all if every one of them restates a row already held -- and a
            // refusal that had already half-applied itself would leave the buffer in a state no
            // producer asked for.
            var held0 = new List<CollateralInputRow>(retained);

            var held = new Dictionary<ExposureIdentity, DateTimeOffset>();
            foreach (var existing in held0)
            {
                var key = ExposureKey(existing);
                if (offered.ContainsKey(key) &&
                    (!held.TryGetValue(key, out var seen) || existing.AsOf > seen))
                {
                    held[key] = existing.AsOf;
                }
            }

            // Three outcomes per identity, decided by observation time against what is already held.
            // Strictly newer is a restatement and replaces; strictly older is a straggler and is
            // dropped; equal continues the observation already held rather than replacing it.
            //
            // Equal used to replace, on the reading that a same-timestamp delivery is a redelivery of
            // the same rows. That is one of two things it can be, and the other one loses data: an
            // observation with more rows than the ingest route accepts in one request must be split
            // across requests, and each later chunk deleted the chunks before it, leaving the snapshot
            // reporting only the last -- silently short rather than visibly missing. Continuing is
            // correct for the chunk case and no worse for the redelivery case, because incoming rows
            // are matched against what is held and only the unmatched remainder is added.
            var stale = new HashSet<ExposureIdentity>();
            var continued = new HashSet<ExposureIdentity>();
            foreach (var (key, asOf) in offered)
            {
                if (!held.TryGetValue(key, out var current))
                {
                    continue;
                }

                if (current > asOf)
                {
                    stale.Add(key);
                }
                else if (current == asOf)
                {
                    continued.Add(key);
                }
            }

            held0.RemoveAll(existing =>
            {
                var key = ExposureKey(existing);
                return offered.ContainsKey(key) && !stale.Contains(key) && !continued.Contains(key);
            });

            // A continued observation is reconciled one of two ways, depending on whether the producer
            // named the piece it is sending.
            //
            // Named: every held row of that chunk is dropped, so the incoming chunk replaces itself
            // exactly. Two identical positions in different chunks are then both kept, because they
            // belong to different chunks -- the case value-matching alone cannot get right.
            //
            // Unnamed: incoming rows are matched by count against what is held, so a redelivered chunk
            // adds nothing. The residual is the one the chunk id exists to remove -- an identical
            // position arriving in a later unnamed chunk reads as a redelivery -- and it is the safer
            // way to be wrong, since it under-counts a duplicate rather than double-counting a retry.
            //
            // Only chunks the delivery is actually replacing. A row is enrolled here on the strength of
            // its own AsOf, not its identity's: a batch may restate an identity at the current time in
            // one chunk and carry a straggler for the same identity at an older time in another, and
            // the straggler is dropped by the AsOf test below rather than added. Enrolling its chunk
            // anyway would delete the rows retained under that name and put nothing back -- the chunk
            // would be replaced by a row that never lands.
            var redeliveredChunks = new HashSet<(ExposureIdentity Identity, string ChunkId)>();
            foreach (var row in rows)
            {
                var key = ExposureKey(row);
                if (!string.IsNullOrWhiteSpace(row.ChunkId) &&
                    continued.Contains(key) &&
                    row.AsOf == offered[key])
                {
                    redeliveredChunks.Add((key, row.ChunkId.Trim()));
                }
            }

            if (redeliveredChunks.Count > 0)
            {
                held0.RemoveAll(existing =>
                    !string.IsNullOrWhiteSpace(existing.ChunkId) &&
                    redeliveredChunks.Contains((ExposureKey(existing), existing.ChunkId.Trim())));
            }

            // Keyed by the folded identity rather than the raw record. Record equality compares the
            // identity strings ordinally while ExposureKey and BuildSnapshots fold their case, so a
            // retry that differs only in casing -- ACME against acme -- would miss the match, be
            // appended, and double that counterparty's exposure, collateral and margin.
            var alreadyHeld = new Dictionary<RetainedRowKey, int>();
            if (continued.Count > 0)
            {
                foreach (var existing in held0)
                {
                    if (!continued.Contains(ExposureKey(existing)))
                    {
                        continue;
                    }

                    var key = RetainedRowKey.For(existing);
                    alreadyHeld[key] = alreadyHeld.TryGetValue(key, out var count) ? count + 1 : 1;
                }
            }

            foreach (var row in rows)
            {
                var key = ExposureKey(row);

                // Per exposure, not per batch: a delivery restating one exposure with a stale reading
                // and another with a fresh one keeps the fresh half rather than being dropped whole.
                if (stale.Contains(key))
                {
                    continue;
                }

                // And within the winning identity, only the winning observation. A batch carrying rows
                // for one identity at two different times is not two simultaneous positions -- it is a
                // restatement plus a straggler, and summing both would fold a superseded position back
                // into exposure. Rows sharing the winning AsOf are the simultaneous case and all survive.
                if (row.AsOf != offered[key])
                {
                    continue;
                }

                // A named chunk has already had its held rows dropped above, so nothing of it remains
                // to match against and every row it carries is added.
                var retainedKey = RetainedRowKey.For(row);
                if (string.IsNullOrWhiteSpace(row.ChunkId) &&
                    alreadyHeld.TryGetValue(retainedKey, out var remaining) &&
                    remaining > 0)
                {
                    alreadyHeld[retainedKey] = remaining - 1;
                    continue;
                }

                held0.Add(row);
            }

            // Checked before eviction, because eviction is what would hide it: an observation past the
            // window is the oldest-or-only candidate, and RemoveAll then takes every row it owns.
            if (HasObservationLargerThanWindow(held0))
            {
                return CollateralIngestOutcome.ObservationExceedsWindow;
            }

            EvictWholeObservations(held0);
            retained.Clear();
            retained.AddRange(held0);
            return CollateralIngestOutcome.Retained;
        }
    }

    /// <summary>
    /// Whether any single observation — one identity at one <c>AsOf</c> — now holds more rows than the
    /// window can retain. Such an observation cannot be buffered at all: it is evicted whole, so it
    /// would delete itself and report that counterparty as absent.
    /// </summary>
    private static bool HasObservationLargerThanWindow(List<CollateralInputRow> rows)
    {
        if (rows.Count <= MaxBufferedRows)
        {
            return false;
        }

        var sizes = new Dictionary<(ExposureIdentity Identity, DateTimeOffset AsOf), int>();
        foreach (var row in rows)
        {
            var key = (ExposureKey(row), row.AsOf);
            var size = sizes.TryGetValue(key, out var count) ? count + 1 : 1;
            if (size > MaxBufferedRows)
            {
                return true;
            }

            sizes[key] = size;
        }

        return false;
    }

    /// <summary>
    /// Drops entire observations from the oldest end until the window fits.
    /// <para>
    /// Whole observations, not whole rows: an observation may be several simultaneous positions
    /// sharing an identity and an <c>AsOf</c>, and
    /// <see cref="CollateralExposureService.BuildSnapshots"/> treats whatever survives as the complete
    /// current exposure. Trimming by row count could cut through such a set — an overage of one leaves
    /// one of two positions standing — and the snapshot would silently understate mark-to-market,
    /// collateral and margin rather than reporting a counterparty as missing.
    /// </para>
    /// </summary>
    private static void EvictWholeObservations(List<CollateralInputRow> rows)
    {
        if (rows.Count <= MaxBufferedRows)
        {
            return;
        }

        // One pass for the whole overage, not one per evicted observation. A full batch arriving at the
        // cap would otherwise drive a full minimum scan and a full RemoveAll per excess observation --
        // tens of millions of comparisons while holding the gate, which blocks every snapshot and
        // ingest in the process.
        var sizes = new Dictionary<(ExposureIdentity Identity, DateTimeOffset AsOf), int>();
        foreach (var row in rows)
        {
            var key = (ExposureKey(row), row.AsOf);
            sizes[key] = sizes.TryGetValue(key, out var count) ? count + 1 : 1;
        }

        // Oldest by observation time, not by insertion order: a delayed first reading can be inserted
        // after a current one, and trimming from the head would discard the current exposure and keep
        // the stale arrival.
        var doomed = new HashSet<(ExposureIdentity Identity, DateTimeOffset AsOf)>();
        var surplus = rows.Count - MaxBufferedRows;
        foreach (var entry in sizes.OrderBy(static entry => entry.Key.AsOf))
        {
            if (surplus <= 0)
            {
                break;
            }

            doomed.Add(entry.Key);
            surplus -= entry.Value;
        }

        rows.RemoveAll(row => doomed.Contains((ExposureKey(row), row.AsOf)));
    }

    /// <summary>
    /// The whole current picture, without consuming it.
    /// <para>
    /// Every retained row is a live exposure, and <see cref="CollateralExposureService.BuildSnapshots"/>
    /// treats what it is handed as the complete set, so there is no honest read limit: any subset
    /// silently drops counterparties out of net exposure, coverage, and breach evaluation with nothing
    /// to signal it. The window cap is what bounds this — retention and reporting are the same number
    /// by construction rather than two limits that can drift apart.
    /// </para>
    /// <para>
    /// Reading must also leave the buffer intact. Draining on read made each snapshot cover only the
    /// rows arriving since the previous reader, so two operators looking at the same moment saw
    /// different exposure and the second frequently saw none.
    /// </para>
    /// </summary>
    public IReadOnlyList<CollateralInputRow> SnapshotCurrent(CollateralTenantScope scope)
    {
        lock (_gate)
        {
            return _byScope.TryGetValue(scope, out var rows) ? rows.ToArray() : [];
        }
    }

    private static ExposureIdentity ExposureKey(CollateralInputRow row)
        => ExposureIdentity.For(row.Counterparty, row.ProductType, row.CollateralType, row.Currency);
}

/// <summary>
/// Counterparty, product type, and collateral type as three compared fields rather than one joined
/// string. Joining with a delimiter is not injective when a component may contain it: the ingest route
/// accepts these values verbatim, so <c>("A:B", "C", "cash")</c> and <c>("A", "B:C", "cash")</c> would
/// share a key, and a delivery for either would evict the other — silently understating exposure.
/// <para>
/// Case is folded once here because <see cref="CollateralExposureService.BuildSnapshots"/> groups
/// case-insensitively; comparing the folded fields keeps identity and aggregation in agreement.
/// </para>
/// </summary>
/// <summary>
/// A retained row compared the way the exposure it belongs to is: identity folded exactly as
/// <see cref="ExposureIdentity"/> folds it, financial values compared as written. Used to recognise a
/// redelivered row among what is already held, where raw record equality would compare the identity
/// strings ordinally and miss a retry that differs only in casing.
/// </summary>
internal readonly record struct RetainedRowKey(
    ExposureIdentity Identity,
    DateTimeOffset AsOf,
    decimal PositionNotional,
    decimal MarkToMarket,
    decimal CollateralBalance,
    decimal InitialMargin,
    decimal VariationMargin)
{
    public static RetainedRowKey For(CollateralInputRow row)
        => new(
            ExposureIdentity.For(row.Counterparty, row.ProductType, row.CollateralType, row.Currency),
            row.AsOf,
            row.PositionNotional,
            row.MarkToMarket,
            row.CollateralBalance,
            row.InitialMargin,
            row.VariationMargin);
}

internal readonly record struct ExposureIdentity(string Counterparty, string ProductType, string CollateralType, string? Currency)
{
    // Currency is part of the identity because it is part of the grouping: without it a EUR
    // restatement would replace the same counterparty's USD exposure instead of standing beside it.
    public static ExposureIdentity For(string? counterparty, string? productType, string? collateralType, string? currency)
        => new(Fold(counterparty), Fold(productType), Fold(collateralType), CollateralExposureService.NormalizeCurrency(currency));

    // Trimmed as well as lowercased, matching CollateralExposureService.Normalize. Folding one and
    // not the other would make this identity disagree with the grouping the snapshot builder does,
    // so a padded restatement would neither replace the row it restates nor be summed with it.
    private static string Fold(string? value)
        => CollateralExposureService.Normalize(value).ToLowerInvariant();
}
