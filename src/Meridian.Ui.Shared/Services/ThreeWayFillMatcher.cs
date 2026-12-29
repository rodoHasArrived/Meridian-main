using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

/// <summary>Fill-level difference types reported by the three-way comparison.</summary>
public static class ThreeWayFillClassification
{
    public const string MissingFillInLedger = "MissingFillInLedger";
    public const string MissingFillAtBroker = "MissingFillAtBroker";
    public const string QuantityMismatch = "QuantityMismatch";
    public const string PriceMismatch = "PriceMismatch";
    public const string FeeMismatch = "FeeMismatch";
    public const string TimingOnly = "TimingOnly";
    public const string FillMatched = "FillMatched";
    public const string FillCoverageUnavailable = "FillCoverageUnavailable";
}

/// <summary>
/// Pairs broker fills with posted Meridian fills and classifies each difference. Pairing never
/// guesses across symbols or sides: an exact broker activity id wins, then the client order id,
/// then an economic match (same symbol, side and quantity, price within tolerance, close in time).
/// </summary>
public static class ThreeWayFillMatcher
{
    /// <summary>Check status for a difference explained only by when each source observed the fill.</summary>
    public const string TimingStatus = "Timing";

    /// <summary>
    /// Check status when fill evidence is unavailable. It is recorded and counted, never read as
    /// clean, but it does not block the balance comparison that existed before fill matching.
    /// </summary>
    public const string NotComparedStatus = "NotCompared";

    /// <summary>Statuses that are recorded on the receipt but never queued as breaks.</summary>
    public static bool IsInformational(string status) => status is TimingStatus or NotComparedStatus;

    public static IReadOnlyList<ThreeWayReconciliationCheckDto> Match(
        ThreeWaySourceSnapshotDto ledger,
        ThreeWaySourceSnapshotDto broker,
        decimal priceTolerance,
        decimal feeTolerance,
        TimeSpan timeWindow)
    {
        // Neither source captured fill evidence (older receipts, providers without activity sync):
        // keep the balance-only comparison exactly as it was, with no fill checks at all.
        if (!ledger.FillCoverageComplete && !broker.FillCoverageComplete)
            return [];

        // Fill evidence from a source that failed coverage (stale, wrong account, unsupported) is not trusted.
        if (!ledger.FillCoverageComplete || !broker.FillCoverageComplete
            || ledger.CoverageFailures.Count > 0 || broker.CoverageFailures.Count > 0)
        {
            return
            [
                new ThreeWayReconciliationCheckDto("fill:coverage", "fill", null, null, "ledger", "broker", null, null, 0m,
                    NotComparedStatus, "Fill-level evidence is incomplete for the ledger or broker, so fills were not compared.")
                {
                    Classification = ThreeWayFillClassification.FillCoverageUnavailable
                }
            ];
        }

        // Each stage looks candidates up by the identity it pairs on instead of testing every
        // remaining broker fill, so a day's fills pair in near-linear time. Within a candidate
        // group, the earliest broker fill in snapshot order still wins every tie, as before.
        var ledgerFills = ledger.Fills;
        var brokerFills = broker.Fills;
        var ledgerPaired = new bool[ledgerFills.Count];
        var brokerPaired = new bool[brokerFills.Count];
        var pairs = new List<(ThreeWayFillDto Ledger, ThreeWayFillDto Broker)>();

        // 1. Exact broker activity id (fills recovered over REST carry it into the journal).
        var byActivityId = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
        for (var b = 0; b < brokerFills.Count; b++)
        {
            if (brokerFills[b].BrokerActivityId is not { } activityId)
                continue;
            if (!byActivityId.TryGetValue(activityId, out var queue))
                byActivityId[activityId] = queue = new Queue<int>();
            queue.Enqueue(b);
        }
        for (var l = 0; l < ledgerFills.Count; l++)
        {
            if (ledgerFills[l].BrokerActivityId is { } activityId
                && byActivityId.TryGetValue(activityId, out var queue) && queue.TryDequeue(out var b))
                Pair(l, b);
        }

        // 2. Client order id, when the broker side mapped it; partial fills pair by quantity, then time.
        var byClientOrderId = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var b = 0; b < brokerFills.Count; b++)
        {
            if (brokerPaired[b] || brokerFills[b].ClientOrderId is not { } clientOrderId)
                continue;
            if (!byClientOrderId.TryGetValue(clientOrderId, out var group))
                byClientOrderId[clientOrderId] = group = [];
            group.Add(b);
        }
        for (var l = 0; l < ledgerFills.Count; l++)
        {
            var ledgerFill = ledgerFills[l];
            if (ledgerPaired[l] || ledgerFill.ClientOrderId is not { } clientOrderId
                || !byClientOrderId.TryGetValue(clientOrderId, out var group))
                continue;
            var best = -1;
            var bestQuantityRank = 0;
            var bestDistance = TimeSpan.Zero;
            foreach (var b in group)
            {
                var fill = brokerFills[b];
                if (brokerPaired[b] || !SameInstrument(fill, ledgerFill))
                    continue;
                var quantityRank = fill.Quantity == ledgerFill.Quantity ? 0 : 1;
                var distance = (fill.ExecutedAtUtc - ledgerFill.ExecutedAtUtc).Duration();
                if (best < 0 || quantityRank < bestQuantityRank
                    || quantityRank == bestQuantityRank && distance < bestDistance)
                    (best, bestQuantityRank, bestDistance) = (b, quantityRank, distance);
            }
            if (best >= 0)
                Pair(l, best);
        }

        // 3. Economic match for streamed fills that carry neither id on the broker side. Candidates
        // share symbol, side and quantity; each group is ordered by execution time so only fills
        // inside the time window are examined.
        var byEconomics = new Dictionary<EconomicKey, List<int>>(EconomicKeyComparer.Instance);
        for (var b = 0; b < brokerFills.Count; b++)
        {
            if (brokerPaired[b])
                continue;
            var fill = brokerFills[b];
            var key = new EconomicKey(fill.Symbol, fill.Side, fill.Quantity);
            if (!byEconomics.TryGetValue(key, out var group))
                byEconomics[key] = group = [];
            group.Add(b);
        }
        foreach (var group in byEconomics.Values)
            group.Sort((left, right) => brokerFills[left].ExecutedAtUtc.UtcTicks != brokerFills[right].ExecutedAtUtc.UtcTicks
                ? brokerFills[left].ExecutedAtUtc.UtcTicks.CompareTo(brokerFills[right].ExecutedAtUtc.UtcTicks)
                : left.CompareTo(right));
        for (var l = 0; l < ledgerFills.Count; l++)
        {
            var ledgerFill = ledgerFills[l];
            if (ledgerPaired[l] || timeWindow < TimeSpan.Zero
                || !byEconomics.TryGetValue(new EconomicKey(ledgerFill.Symbol, ledgerFill.Side, ledgerFill.Quantity), out var group))
                continue;
            var ledgerTicks = ledgerFill.ExecutedAtUtc.UtcTicks;
            var windowTicks = timeWindow.Ticks;
            // First fill no earlier than the window start; ticks are bounded, so the difference cannot overflow.
            int low = 0, high = group.Count;
            while (low < high)
            {
                var mid = (low + high) >>> 1;
                if (brokerFills[group[mid]].ExecutedAtUtc.UtcTicks - ledgerTicks < -windowTicks)
                    low = mid + 1;
                else
                    high = mid;
            }
            var best = -1;
            var bestDistance = TimeSpan.Zero;
            for (var i = low; i < group.Count; i++)
            {
                var b = group[i];
                var fill = brokerFills[b];
                if (fill.ExecutedAtUtc.UtcTicks - ledgerTicks > windowTicks)
                    break;
                if (brokerPaired[b] || Math.Abs(fill.Price - ledgerFill.Price) > priceTolerance)
                    continue;
                var distance = (fill.ExecutedAtUtc - ledgerFill.ExecutedAtUtc).Duration();
                if (best < 0 || distance < bestDistance || distance == bestDistance && b < best)
                    (best, bestDistance) = (b, distance);
            }
            if (best >= 0)
                Pair(l, best);
        }

        var unmatchedBroker = new List<ThreeWayFillDto>();
        for (var b = 0; b < brokerFills.Count; b++)
        {
            if (!brokerPaired[b])
                unmatchedBroker.Add(brokerFills[b]);
        }
        var unmatchedLedger = new List<ThreeWayFillDto>();
        for (var l = 0; l < ledgerFills.Count; l++)
        {
            if (!ledgerPaired[l])
                unmatchedLedger.Add(ledgerFills[l]);
        }

        var checks = new List<ThreeWayReconciliationCheckDto>();
        foreach (var (ledgerFill, brokerFill) in pairs)
            checks.Add(ComparePair(ledgerFill, brokerFill, broker.AsOfUtc, priceTolerance, feeTolerance, timeWindow));
        foreach (var brokerFill in unmatchedBroker)
        {
            checks.Add(Check(brokerFill, null, brokerFill, "Break", ThreeWayFillClassification.MissingFillInLedger,
                brokerFill.Quantity, null, 0m,
                $"Broker fill {brokerFill.BrokerActivityId} ({brokerFill.Side} {brokerFill.Quantity} {brokerFill.Symbol} at {brokerFill.Price}) has no posted Meridian fill."));
        }
        foreach (var ledgerFill in unmatchedLedger)
        {
            // The broker observation is older than the ledger cut; a fill after it is not yet observable.
            var notYetObserved = ledgerFill.ExecutedAtUtc > broker.AsOfUtc - timeWindow;
            checks.Add(Check(ledgerFill, ledgerFill, null, notYetObserved ? TimingStatus : "Break",
                notYetObserved ? ThreeWayFillClassification.TimingOnly : ThreeWayFillClassification.MissingFillAtBroker,
                ledgerFill.Quantity, null, 0m,
                notYetObserved
                    ? $"Posted fill {ledgerFill.FillKey} executed after the retained broker observation; recheck on the next comparison."
                    : $"Posted fill {ledgerFill.FillKey} ({ledgerFill.Side} {ledgerFill.Quantity} {ledgerFill.Symbol} at {ledgerFill.Price}) has no broker fill."));
        }
        return checks;

        void Pair(int ledgerIndex, int brokerIndex)
        {
            ledgerPaired[ledgerIndex] = true;
            brokerPaired[brokerIndex] = true;
            pairs.Add((ledgerFills[ledgerIndex], brokerFills[brokerIndex]));
        }
    }

    private static ThreeWayReconciliationCheckDto ComparePair(ThreeWayFillDto ledgerFill, ThreeWayFillDto brokerFill,
        DateTimeOffset brokerAsOf, decimal priceTolerance, decimal feeTolerance, TimeSpan timeWindow)
    {
        if (ledgerFill.Quantity != brokerFill.Quantity)
        {
            return Check(brokerFill, ledgerFill, brokerFill, "Break", ThreeWayFillClassification.QuantityMismatch,
                ledgerFill.Quantity, brokerFill.Quantity, 0m,
                $"Matched fill quantity differs: ledger {ledgerFill.Quantity}, broker {brokerFill.Quantity}.");
        }
        if (Math.Abs(ledgerFill.Price - brokerFill.Price) > priceTolerance)
        {
            return Check(brokerFill, ledgerFill, brokerFill, "Break", ThreeWayFillClassification.PriceMismatch,
                ledgerFill.Price, brokerFill.Price, priceTolerance,
                $"Matched fill price differs: ledger {ledgerFill.Price}, broker {brokerFill.Price}.");
        }
        // A broker that reports no commission gives no fee evidence; only reported fees are compared.
        if (brokerFill.Commission is { } brokerFee && Math.Abs((ledgerFill.Commission ?? 0m) - brokerFee) > feeTolerance)
        {
            return Check(brokerFill, ledgerFill, brokerFill, "Break", ThreeWayFillClassification.FeeMismatch,
                ledgerFill.Commission ?? 0m, brokerFee, feeTolerance,
                $"Matched fill commission differs: ledger {ledgerFill.Commission ?? 0m}, broker {brokerFee}.");
        }
        if ((ledgerFill.ExecutedAtUtc - brokerFill.ExecutedAtUtc).Duration() > timeWindow
            || ledgerFill.ExecutedAtUtc > brokerAsOf != brokerFill.ExecutedAtUtc > brokerAsOf)
        {
            return Check(brokerFill, ledgerFill, brokerFill, TimingStatus, ThreeWayFillClassification.TimingOnly,
                ledgerFill.Quantity, brokerFill.Quantity, 0m,
                "Matched fill economics agree; only the recorded execution times differ.");
        }
        return Check(brokerFill, ledgerFill, brokerFill, "Matched", ThreeWayFillClassification.FillMatched,
            ledgerFill.Quantity, brokerFill.Quantity, 0m, "Broker and posted fill agree.");
    }

    private static ThreeWayReconciliationCheckDto Check(ThreeWayFillDto subject, ThreeWayFillDto? ledgerFill,
        ThreeWayFillDto? brokerFill, string status, string classification, decimal? ledgerAmount, decimal? brokerAmount,
        decimal tolerance, string explanation)
    {
        // A stable subject per execution: the broker activity id when the broker saw it, else Meridian's fill id.
        var key = brokerFill?.BrokerActivityId ?? ledgerFill?.FillKey ?? subject.FillKey;
        var evidence = new List<string>();
        if (brokerFill?.BrokerActivityId is { } activityId)
            evidence.Add("broker-activity:" + activityId);
        if (brokerFill?.BrokerOrderId is { } brokerOrderId)
            evidence.Add("broker-order:" + brokerOrderId);
        if ((ledgerFill?.ClientOrderId ?? brokerFill?.ClientOrderId) is { } clientOrderId)
            evidence.Add("order:" + clientOrderId);
        if (ledgerFill is not null)
        {
            if (ledgerFill.FillKey.StartsWith("ledger:", StringComparison.Ordinal))
                evidence.Add("fill:" + ledgerFill.FillKey["ledger:".Length..]);
            evidence.AddRange(ledgerFill.JournalEntryIds.Select(id => "journal-entry:" + id));
        }
        return new ThreeWayReconciliationCheckDto("fill:" + key, "fill", null, subject.Symbol, "ledger", "broker",
            ledgerAmount, brokerAmount, tolerance, status, explanation)
        {
            Classification = classification,
            EvidenceIds = evidence
        };
    }

    private static bool SameInstrument(ThreeWayFillDto left, ThreeWayFillDto right)
        => string.Equals(left.Symbol, right.Symbol, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.Side, right.Side, StringComparison.OrdinalIgnoreCase);

    /// <summary>Symbol and side compared as <see cref="SameInstrument"/> does, plus exact quantity.</summary>
    private readonly record struct EconomicKey(string? Symbol, string? Side, decimal Quantity);

    private sealed class EconomicKeyComparer : IEqualityComparer<EconomicKey>
    {
        public static readonly EconomicKeyComparer Instance = new();

        public bool Equals(EconomicKey left, EconomicKey right)
            => left.Quantity == right.Quantity
                && string.Equals(left.Symbol, right.Symbol, StringComparison.OrdinalIgnoreCase)
                && string.Equals(left.Side, right.Side, StringComparison.OrdinalIgnoreCase);

        // decimal hashes by value, so 100 and 100.00 share a group exactly as == pairs them.
        public int GetHashCode(EconomicKey key) => HashCode.Combine(
            key.Symbol is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(key.Symbol),
            key.Side is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(key.Side),
            key.Quantity);
    }
}
