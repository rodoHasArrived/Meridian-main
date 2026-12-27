using FluentAssertions;
using NSubstitute;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Strategies.Services;

namespace Meridian.Tests.Strategies;

/// <summary>
/// Proves the indexed <see cref="StrategyPositionAccountingProjector.Project"/> returns exactly what
/// the previous per-account full-journal scan returned: the same positions in the same order, with
/// the same quantities, basis, identities, failures and evidence references in the same order.
/// </summary>
/// <remarks>
/// Each seeded population mixes long and short positions, journals with several lines on one
/// account, valuation marks, unsupported and mismatched evidence, account ids and symbols that
/// differ only by case, and receipts with no account id, a related symbol, either side and
/// missing versioned evidence. <see cref="ReferenceProjector"/> is the unchanged pre-index code.
/// Account ids rotate deterministically through every variant instead of being drawn from the
/// seeded generator, so each population covers every case-variant and missing account id.
/// </remarks>
public sealed class StrategyPositionAccountingProjectorEquivalenceTests
{
    private static readonly string?[] AccountIds = ["acct-A", "ACCT-a", "acct-B", null];
    private static readonly string[] Symbols = ["AAA", "aaa", "BBB", "CCC"];

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void IndexedProjection_MatchesPerAccountScan(int seed)
    {
        var random = new Random(seed);
        var ledger = new Meridian.Ledger.Ledger(LedgerPolicy.Trading());
        var start = new DateTimeOffset(2026, 3, 2, 14, 30, 0, TimeSpan.Zero);
        var timestamps = new List<DateTimeOffset>();
        for (var index = 0; index < 160; index++)
        {
            var at = start.AddHours(index);
            timestamps.Add(at);
            PostRandomJournal(ledger, random, at, AccountIds[(index * 5 + seed) % (AccountIds.Length - 1)]!);
        }

        var receipts = Enumerable.Range(0, 40)
            .Select(index => RandomReceipt(random, timestamps, AccountIds[(index * 3 + seed) % AccountIds.Length]))
            .ToArray();
        var journals = ledger.Journal;

        var expected = ReferenceProjector.Project(journals, receipts);
        var actual = StrategyPositionAccountingProjector.Project(journals, receipts);

        expected.Should().NotBeEmpty();
        actual.Should().BeEquivalentTo(expected, options => options.WithStrictOrdering());
        actual.Select(static position => position.EvidenceReferences)
            .Should().BeEquivalentTo(expected.Select(static position => position.EvidenceReferences),
                options => options.WithStrictOrdering());
        AssertLedgerOverloadMatches(ledger, receipts, expected);
    }

    /// <summary>
    /// Posting order differs from journal order, so the ledger's own running totals accumulate in
    /// a different sequence and its accounts are first seen in a different order. The ledger
    /// overload must still return exactly what replaying the journal returned.
    /// </summary>
    [Theory]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    public void LedgerProjection_PostedOutOfTimeOrder_MatchesJournalReplay(int seed)
    {
        var random = new Random(seed);
        var ledger = new Meridian.Ledger.Ledger(LedgerPolicy.Trading());
        var start = new DateTimeOffset(2026, 3, 2, 14, 30, 0, TimeSpan.Zero);
        var timestamps = new List<DateTimeOffset>();
        foreach (var index in Enumerable.Range(0, 160).OrderBy(_ => random.Next()).ToArray())
        {
            var at = start.AddHours(index / 2);
            timestamps.Add(at);
            PostRandomJournal(ledger, random, at, AccountIds[(index * 5 + seed) % (AccountIds.Length - 1)]!);
        }

        var receipts = Enumerable.Range(0, 40)
            .Select(index => RandomReceipt(random, timestamps, AccountIds[(index * 3 + seed) % AccountIds.Length]))
            .ToArray();

        var expected = ReferenceProjector.Project(ledger.Journal, receipts);

        expected.Should().NotBeEmpty();
        AssertLedgerOverloadMatches(ledger, receipts, expected);
    }

    [Fact]
    public void LedgerProjection_OtherReadOnlyLedger_StillValidatesItsJournal()
    {
        var ledger = new Meridian.Ledger.Ledger(LedgerPolicy.Trading());
        PostTrade(ledger, new DateTimeOffset(2026, 3, 2, 14, 30, 0, TimeSpan.Zero), "acct-A", "AAA",
            [new(SecurityTradePostingKind.OpenLong, 10m, 1_000m)]);
        var view = Substitute.For<IReadOnlyLedger>();
        view.Journal.Returns(ledger.Journal);

        StrategyPositionAccountingProjector.Project(view, [])
            .Should().BeEquivalentTo(ReferenceProjector.Project(ledger.Journal, []), options => options.WithStrictOrdering());

        var repeated = Substitute.For<IReadOnlyLedger>();
        repeated.Journal.Returns([ledger.Journal[0], ledger.Journal[0]]);
        var project = () => StrategyPositionAccountingProjector.Project(repeated, []);
        project.Should().Throw<LedgerValidationException>();
    }

    private static void AssertLedgerOverloadMatches(Meridian.Ledger.Ledger ledger, IReadOnlyList<AssetEventCashFlow> receipts,
        IReadOnlyList<StrategyPositionAccountingEvidence> expected)
    {
        var actual = StrategyPositionAccountingProjector.Project((IReadOnlyLedger)ledger, receipts);
        actual.Should().BeEquivalentTo(expected, options => options.WithStrictOrdering());
        actual.Select(static position => position.EvidenceReferences)
            .Should().BeEquivalentTo(expected.Select(static position => position.EvidenceReferences),
                options => options.WithStrictOrdering());
        // Same scale as well as value: the balances are accumulated in the same order.
        actual.Select(static position => position.MonetaryBasis?.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Should().Equal(expected.Select(static position => position.MonetaryBasis?.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void JournalWithSeveralLinesOnOneAccount_IsListedOnce()
    {
        var ledger = new Meridian.Ledger.Ledger(LedgerPolicy.Trading());
        var at = new DateTimeOffset(2026, 3, 2, 14, 30, 0, TimeSpan.Zero);
        PostTrade(ledger, at, "acct-A", "AAA",
            [new(SecurityTradePostingKind.OpenLong, 10m, 1_000m), new(SecurityTradePostingKind.OpenLong, 5m, 510m)]);

        var position = StrategyPositionAccountingProjector.Project(ledger.Journal, []).Should().ContainSingle().Which;

        position.Quantity.Should().Be(15m);
        position.MonetaryBasis.Should().Be(1_510m);
        position.EvidenceReferences.Should().ContainSingle()
            .Which.Should().Be($"journal:{ledger.Journal[0].JournalEntryId:D}");
        StrategyPositionAccountingProjector.Project(ledger.Journal, [])
            .Should().BeEquivalentTo(ReferenceProjector.Project(ledger.Journal, []), options => options.WithStrictOrdering());
    }

    private static void PostRandomJournal(Meridian.Ledger.Ledger ledger, Random random, DateTimeOffset at, string account)
    {
        var symbol = Symbols[random.Next(Symbols.Length)];
        switch (random.Next(8))
        {
            case 0 or 1 or 2:
                PostTrade(ledger, at, account, symbol, [new(SecurityTradePostingKind.OpenLong, 1m + random.Next(20), 100m + random.Next(900))]);
                break;
            case 3:
                PostTrade(ledger, at, account, symbol, [new(SecurityTradePostingKind.OpenShort, 1m + random.Next(20), 100m + random.Next(900))]);
                break;
            case 4:
                PostTrade(ledger, at, account, symbol,
                [
                    new(SecurityTradePostingKind.OpenLong, 1m + random.Next(5), 100m + random.Next(100)),
                    new(SecurityTradePostingKind.OpenLong, 1m + random.Next(5), 100m + random.Next(100))
                ]);
                break;
            case 5:
                {
                    var securities = SecuritiesAccount(account, symbol);
                    ledger.PostLines(at, "Synthetic fair-value mark",
                        [(securities, 3m, 0m), (LedgerAccounts.Cash, 0m, 3m)],
                        new JournalEntryMetadata(ActivityType: "fair-value-mark", Symbol: symbol, FinancialAccountId: account));
                    break;
                }
            case 6:
                {
                    var securities = SecuritiesAccount(account, symbol);
                    ledger.PostLines(at, "Synthetic asset event without retained effect",
                        [(securities, 1m, 0m), (LedgerAccounts.Cash, 0m, 1m)],
                        new JournalEntryMetadata(ActivityType: "asset_event_split", Symbol: symbol, FinancialAccountId: account));
                    break;
                }
            default:
                ledger.PostLines(at, "Synthetic cash movement",
                    [(LedgerAccounts.Cash, 5m, 0m), (LedgerAccounts.CapitalAccount, 0m, 5m)]);
                break;
        }
    }

    private static void PostTrade(Meridian.Ledger.Ledger ledger, DateTimeOffset at, string account, string symbol,
        SecurityTradePosting[] legs)
    {
        var metadata = SecurityTradePositionEvidence.WithPostings(
            new(Symbol: symbol, FinancialAccountId: account), legs, SecurityLotUnitKind.Shares, 1m);
        ledger.PostLines(at, $"Synthetic trade {symbol}", legs.SelectMany(leg =>
            SecurityTradePostingProjector.Project(leg, LedgerSecurityKey.From(metadata.SecurityId, symbol), account)).ToArray(), metadata);
    }

    private static LedgerAccount SecuritiesAccount(string account, string symbol)
        => SecurityTradePostingProjector.Project(new(SecurityTradePostingKind.OpenLong, 1m, 1m),
                LedgerSecurityKey.From(null, symbol), account)
            .First(static line => line.Debit > 0m).Account;

    private static AssetEventCashFlow RandomReceipt(Random random, IReadOnlyList<DateTimeOffset> timestamps, string? account)
    {
        var symbol = Symbols[random.Next(Symbols.Length)];
        var related = random.Next(3) == 0 ? Symbols[random.Next(Symbols.Length)] : null;
        var units = (random.Next(2) == 0 ? -1L : 1L) * (1 + random.Next(10));
        var versioned = random.Next(4) != 0;
        return new AssetEventCashFlow(timestamps[random.Next(timestamps.Count)], 0m, symbol, AssetEventType.Split,
            units, 0m, RelatedSymbol: related, PositionFactor: 2m)
        {
            AccountId = account,
            PositionEvidenceVersion = versioned ? 1 : 0,
            QuantityUnit = versioned ? SecurityLotUnitKind.Shares : null,
            LotMultiplier = versioned ? 1m : null,
            FunctionalCurrency = versioned ? (random.Next(5) == 0 ? "EUR" : "USD") : null
        };
    }

    /// <summary>The projector as it was before the per-account index, kept verbatim as the oracle.</summary>
    private static class ReferenceProjector
    {
        public static IReadOnlyList<StrategyPositionAccountingEvidence> Project(IReadOnlyList<JournalEntry> journals,
            IReadOnlyList<AssetEventCashFlow> receipts, IChartOfAccounts? chart = null)
        {
            chart ??= StandardChartOfAccounts.Instance;
            var ledger = new Meridian.Ledger.Ledger();
            foreach (var journal in journals)
                ledger.Post(journal);
            var result = new List<StrategyPositionAccountingEvidence>();
            foreach (var summary in ledger.SummarizeAccounts())
            {
                if (!chart.TryGetRegistered(summary.Account, out var role)
                    || role is not (LedgerAccountRole.Securities or LedgerAccountRole.ShortSecuritiesPayable))
                    continue;
                var account = summary.Account;
                var isShort = role == LedgerAccountRole.ShortSecuritiesPayable;
                var sources = journals.Where(journal => journal.Lines.Any(line => line.Account == account)).ToArray();
                var effects = sources.Where(journal => !StrategyPositionAccountingProjector.IsValuation(journal)).ToArray();
                var events = receipts.Where(flow => string.Equals(flow.AccountId, account.FinancialAccountId, StringComparison.OrdinalIgnoreCase)
                    && (flow.UnitsImpacted < 0m) == isShort
                    && (string.Equals(flow.Symbol, account.Symbol, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(flow.RelatedSymbol, account.Symbol, StringComparison.OrdinalIgnoreCase))).ToArray();
                var quantity = 0m;
                string? failure = null;
                var units = new HashSet<SecurityLotUnitKind>();
                var multipliers = new HashSet<decimal>();
                foreach (var journal in effects)
                {
                    if (SecurityTradePositionEvidence.TryRead(journal, out var effect, out var problem, chart) && effect is not null)
                    {
                        quantity += isShort ? -effect.ShortQuantityChange : effect.LongQuantityChange;
                        units.Add(effect.QuantityUnit);
                        multipliers.Add(effect.Multiplier);
                    }
                    else if (journal.Metadata.ActivityType?.StartsWith("asset_event_", StringComparison.Ordinal) != true
                        || !events.Any(flow => flow.Timestamp == journal.Timestamp && flow.Symbol == journal.Metadata.Symbol
                            && string.Equals(flow.AccountId, journal.Metadata.FinancialAccountId, StringComparison.OrdinalIgnoreCase)))
                        failure ??= problem ?? "The journal has no supported position effect.";
                }
                foreach (var flow in events)
                {
                    if (flow.PositionEvidenceVersion != 1 || flow.QuantityUnit is null || flow.LotMultiplier is null || flow.FunctionalCurrency is null)
                    {
                        failure ??= "A processed asset receipt lacks versioned native-unit or currency evidence.";
                        continue;
                    }
                    units.Add(flow.QuantityUnit.Value);
                    multipliers.Add(flow.LotMultiplier.Value);
                    var target = string.IsNullOrWhiteSpace(flow.RelatedSymbol) ? flow.Symbol : flow.RelatedSymbol;
                    var successor = flow.UnitsImpacted * flow.PositionFactor - flow.FractionalUnits;
                    if (string.Equals(flow.Symbol, account.Symbol, StringComparison.OrdinalIgnoreCase))
                        quantity -= flow.UnitsImpacted;
                    if (string.Equals(target, account.Symbol, StringComparison.OrdinalIgnoreCase))
                        quantity += successor;
                }
                var currencies = sources.SelectMany(journal => journal.Lines.Where(line => line.Account == account))
                    .Select(static line => line.Currency?.FunctionalCurrency).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var currency = currencies.Length == 1 ? currencies[0] : null;
                if (units.Count != 1 || multipliers.Count != 1 || multipliers.SingleOrDefault() <= 0m
                    || currency is null || events.Any(flow => !string.Equals(flow.FunctionalCurrency, currency, StringComparison.OrdinalIgnoreCase)))
                    failure ??= "Native units, multipliers or functional currency are missing or disagree.";
                if (isShort ? quantity > 0m : quantity < 0m)
                    failure ??= "The retained position effects have an inconsistent direction.";
                var ids = sources.SelectMany(journal => journal.Lines.Where(line => line.Account == account)
                    .Select(line => line.Dimensions?.InstrumentId
                        ?? (string.Equals(line.Account.Symbol, journal.Metadata.Symbol, StringComparison.OrdinalIgnoreCase) ? journal.Metadata.SecurityId : null))).Distinct().ToArray();
                if (ids.Where(static id => id.HasValue).Distinct().Count() > 1)
                    failure ??= "Position journals disagree on canonical security identity.";
                var marked = sources.Any(StrategyPositionAccountingProjector.IsValuation);
                result.Add(new(account.Symbol!, account.FinancialAccountId, ids.Length == 1 ? ids[0] : null, isShort,
                    failure is null ? quantity : null, marked ? null : summary.Balance,
                    units.Count == 1 ? units.Single().ToString() : null, multipliers.Count == 1 ? multipliers.Single() : null,
                    currency, failure ?? (marked ? "Valuation journals require canonical historical lot-basis evidence." : null),
                    sources.Select(static journal => $"journal:{journal.JournalEntryId:D}")
                        .Concat(events.Select(flow => $"processed-asset:{flow.AccountId}:{flow.Symbol}:{flow.Timestamp:O}:{flow.EventType}")).ToArray()));
            }
            return result;
        }
    }
}
