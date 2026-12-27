using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

/// <summary>
/// Holds the indexed <see cref="ThreeWayFillMatcher"/> to the pairwise matcher it replaced. Small
/// vocabularies force every tie the pairing rules care about: repeated activity and client order
/// ids, case-variant symbols and sides, 10 and 10.0 quantities, equal time distances on both
/// sides of a fill, and value-equal duplicate fills. Every check, in order, must be identical.
/// </summary>
public sealed class ThreeWayFillMatcherEquivalenceTests
{
    private static readonly DateTimeOffset Executed = new(2026, 11, 13, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public void RandomizedPopulations_ProduceTheSameChecksAsThePairwiseMatcher()
    {
        for (var seed = 0; seed < 3_000; seed++)
        {
            var random = new Random(seed);
            var ledgerFills = Fills(random, "ledger", random.Next(0, 30));
            var brokerFills = Fills(random, "broker", random.Next(0, 30));
            // Value-equal duplicates exercise removal by position rather than by equality.
            if (ledgerFills.Count > 0 && random.Next(3) == 0)
                ledgerFills.Add(ledgerFills[random.Next(ledgerFills.Count)]);
            if (brokerFills.Count > 0 && random.Next(3) == 0)
                brokerFills.Insert(random.Next(brokerFills.Count), brokerFills[random.Next(brokerFills.Count)]);
            var ledger = Source("ledger", Executed.AddMinutes(random.Next(-20, 20)), ledgerFills);
            var broker = Source("broker", Executed.AddMinutes(random.Next(-20, 20)), brokerFills);
            var priceTolerance = new[] { 0m, 0.01m, 0.005m }[random.Next(3)];
            var window = new[] { TimeSpan.Zero, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(-1) }[random.Next(4)];

            var expected = PairwiseThreeWayFillMatcher.Match(ledger, broker, priceTolerance, 0.01m, window);
            var actual = ThreeWayFillMatcher.Match(ledger, broker, priceTolerance, 0.01m, window);

            actual.Should().BeEquivalentTo(expected, options => options.WithStrictOrdering(), $"seed {seed}");
        }
    }

    [Fact]
    public void SessionScalePopulation_ProducesTheSameChecksAsThePairwiseMatcher()
    {
        // About 2,000 fills a side across 40 symbols in one session, broker activity shuffled, so
        // economic groups hold many candidates inside each five-minute window.
        var random = new Random(42);
        var ledgerFills = new List<ThreeWayFillDto>();
        var brokerFills = new List<ThreeWayFillDto>();
        for (var i = 0; i < 2_000; i++)
        {
            var symbol = $"SYM{random.Next(40):D2}";
            var side = random.Next(2) == 0 ? "Buy" : "Sell";
            var quantity = random.Next(1, 4) * 100m;
            var price = 50m + random.Next(0, 200) / 100m;
            var executed = Executed.AddSeconds(random.Next(0, 23_400));
            var kind = random.Next(100);
            var activityId = kind < 40 ? $"act-{i}" : null;
            var clientOrderId = kind is >= 40 and < 70 ? $"client-{i / 2}" : null;
            if (random.Next(50) != 0)
                ledgerFills.Add(new ThreeWayFillDto($"fill-{i}", symbol, side, quantity, price, 1m, executed, "evidence:ledger")
                {
                    BrokerActivityId = activityId,
                    ClientOrderId = clientOrderId,
                    JournalEntryIds = [$"journal-{i}"]
                });
            if (random.Next(50) != 0)
                brokerFills.Add(new ThreeWayFillDto($"broker-{i}", symbol, side, quantity, price + random.Next(-1, 2) / 1000m,
                    random.Next(20) == 0 ? 1.5m : 1m, executed.AddSeconds(random.Next(-20, 21)), "evidence:broker")
                {
                    BrokerActivityId = activityId ?? $"stream-{i}",
                    ClientOrderId = clientOrderId
                });
        }
        var ledger = Source("ledger", Executed.AddHours(6), ledgerFills);
        var broker = Source("broker", Executed.AddHours(6), brokerFills.OrderBy(_ => random.Next()).ToArray());

        var expected = PairwiseThreeWayFillMatcher.Match(ledger, broker, 0.001m, 0.01m, TimeSpan.FromMinutes(5));
        var actual = ThreeWayFillMatcher.Match(ledger, broker, 0.001m, 0.01m, TimeSpan.FromMinutes(5));

        actual.Should().BeEquivalentTo(expected, options => options.WithStrictOrdering());
        actual.Select(check => check.Classification).Distinct().Should().Contain(
            [ThreeWayFillClassification.FillMatched, ThreeWayFillClassification.MissingFillInLedger,
             ThreeWayFillClassification.FeeMismatch]);
    }

    [Fact]
    public void EqualTimeDistanceOnBothSides_PrefersTheEarlierBrokerFillInSnapshotOrder()
    {
        var ledgerFill = new ThreeWayFillDto("ledger:f1", "AAPL", "Buy", 10m, 100m, null, Executed, "evidence:ledger");
        var later = new ThreeWayFillDto("broker:later", "AAPL", "Buy", 10m, 100m, null, Executed.AddSeconds(30), "evidence:broker")
        {
            BrokerActivityId = "stream-later"
        };
        var earlier = new ThreeWayFillDto("broker:earlier", "aapl", "BUY", 10.00m, 100m, null, Executed.AddSeconds(-30), "evidence:broker")
        {
            BrokerActivityId = "stream-earlier"
        };

        foreach (var brokerFills in new[] { new[] { later, earlier }, new[] { earlier, later } })
        {
            var ledger = Source("ledger", Executed.AddHours(1), [ledgerFill]);
            var broker = Source("broker", Executed.AddHours(1), brokerFills);

            var actual = ThreeWayFillMatcher.Match(ledger, broker, 0m, 0.01m, TimeSpan.FromMinutes(5));

            actual.Should().BeEquivalentTo(PairwiseThreeWayFillMatcher.Match(ledger, broker, 0m, 0.01m, TimeSpan.FromMinutes(5)),
                options => options.WithStrictOrdering());
            actual[0].CheckId.Should().Be("fill:" + brokerFills[0].BrokerActivityId);
        }
    }

    [Fact]
    public void QuantitiesWithDifferentScale_ShareAnEconomicGroup()
    {
        var ledgerFill = new ThreeWayFillDto("ledger:f1", "AAPL", "Buy", 10m, 100m, null, Executed, "evidence:ledger");
        var brokerFill = new ThreeWayFillDto("broker:b1", "AAPL", "Buy", 10.000m, 100m, null, Executed, "evidence:broker")
        {
            BrokerActivityId = "stream-1"
        };

        var checks = ThreeWayFillMatcher.Match(Source("ledger", Executed, [ledgerFill]), Source("broker", Executed, [brokerFill]),
            0m, 0.01m, TimeSpan.FromMinutes(5));

        checks.Should().ContainSingle().Which.Classification.Should().Be(ThreeWayFillClassification.FillMatched);
    }

    private static List<ThreeWayFillDto> Fills(Random random, string side, int count)
    {
        string[] symbols = ["AAPL", "aapl", "MSFT"];
        string[] sides = ["Buy", "BUY", "Sell"];
        decimal[] quantities = [10m, 10.0m, 20m, 5m];
        decimal[] prices = [100m, 100.00m, 100.005m, 100.02m];
        decimal?[] commissions = [null, 1m, 1.5m];
        string?[] activityIds = [null, null, "a1", "a2", "a3"];
        string?[] clientOrderIds = [null, null, "c1", "c2"];
        var fills = new List<ThreeWayFillDto>(count);
        for (var i = 0; i < count; i++)
        {
            fills.Add(new ThreeWayFillDto($"{side}:{i}", symbols[random.Next(symbols.Length)], sides[random.Next(sides.Length)],
                quantities[random.Next(quantities.Length)], prices[random.Next(prices.Length)],
                commissions[random.Next(commissions.Length)], Executed.AddSeconds(30 * random.Next(-12, 13)), "evidence:" + side)
            {
                BrokerActivityId = activityIds[random.Next(activityIds.Length)],
                ClientOrderId = clientOrderIds[random.Next(clientOrderIds.Length)],
                JournalEntryIds = side == "ledger" ? [$"journal-{i}"] : []
            });
        }
        return fills;
    }

    private static ThreeWaySourceSnapshotDto Source(string name, DateTimeOffset asOf, IReadOnlyList<ThreeWayFillDto> fills)
        => new(name, asOf, "evidence:" + name, null, [], ThreeWayReconciliationOptions.SupportedBasisConvention, [])
        {
            Fills = fills,
            FillCoverageComplete = true
        };
}

/// <summary>
/// The pairwise matcher as it stood before pairing was indexed, kept verbatim as the reference
/// that <see cref="ThreeWayFillMatcherEquivalenceTests"/> compares against.
/// </summary>
internal static class PairwiseThreeWayFillMatcher
{
    /// <summary>Check status for a difference explained only by when each source observed the fill.</summary>
    private const string TimingStatus = "Timing";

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

        var unmatchedLedger = ledger.Fills.ToList();
        var unmatchedBroker = broker.Fills.ToList();
        var pairs = new List<(ThreeWayFillDto Ledger, ThreeWayFillDto Broker)>();

        // 1. Exact broker activity id (fills recovered over REST carry it into the journal).
        foreach (var ledgerFill in unmatchedLedger.Where(fill => fill.BrokerActivityId is not null).ToArray())
        {
            var brokerFill = unmatchedBroker.FirstOrDefault(fill =>
                string.Equals(fill.BrokerActivityId, ledgerFill.BrokerActivityId, StringComparison.Ordinal));
            if (brokerFill is not null)
                Pair(ledgerFill, brokerFill);
        }

        // 2. Client order id, when the broker side mapped it; partial fills pair by quantity, then time.
        foreach (var ledgerFill in unmatchedLedger.Where(fill => fill.ClientOrderId is not null).ToArray())
        {
            var brokerFill = unmatchedBroker
                .Where(fill => string.Equals(fill.ClientOrderId, ledgerFill.ClientOrderId, StringComparison.Ordinal)
                    && SameInstrument(fill, ledgerFill))
                .OrderBy(fill => fill.Quantity == ledgerFill.Quantity ? 0 : 1)
                .ThenBy(fill => (fill.ExecutedAtUtc - ledgerFill.ExecutedAtUtc).Duration())
                .FirstOrDefault();
            if (brokerFill is not null)
                Pair(ledgerFill, brokerFill);
        }

        // 3. Economic match for streamed fills that carry neither id on the broker side.
        foreach (var ledgerFill in unmatchedLedger.ToArray())
        {
            var brokerFill = unmatchedBroker
                .Where(fill => SameInstrument(fill, ledgerFill) && fill.Quantity == ledgerFill.Quantity
                    && Math.Abs(fill.Price - ledgerFill.Price) <= priceTolerance
                    && (fill.ExecutedAtUtc - ledgerFill.ExecutedAtUtc).Duration() <= timeWindow)
                .OrderBy(fill => (fill.ExecutedAtUtc - ledgerFill.ExecutedAtUtc).Duration())
                .FirstOrDefault();
            if (brokerFill is not null)
                Pair(ledgerFill, brokerFill);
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

        void Pair(ThreeWayFillDto ledgerFill, ThreeWayFillDto brokerFill)
        {
            unmatchedLedger.Remove(ledgerFill);
            unmatchedBroker.Remove(brokerFill);
            pairs.Add((ledgerFill, brokerFill));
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
}
