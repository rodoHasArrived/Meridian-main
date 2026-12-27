using Meridian.Contracts.SecurityMaster;
using System.Text.Json;
using FluentAssertions;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Tests.Ledger;

public sealed class LedgerCashFlowCategoryEvidenceTests
{
    [Theory]
    [InlineData("partial")]
    [InlineData("missing")]
    [InlineData("unknown")]
    [InlineData("mixed")]
    [InlineData("foreign")]
    [InlineData("version")]
    [InlineData("ungrouped")]
    public void InvalidRetainedActivityCategory_RefusesReporting(string defect)
    {
        var entry = Disposal();
        var tags = entry.Metadata.Tags!.ToDictionary(pair => pair.Key, pair => pair.Value);
        var keys = tags.Keys.Where(key => key.StartsWith("cash-flow.category.")).ToArray();
        switch (defect)
        {
            case "partial":
                tags.Remove(keys[0]);
                break;
            case "missing":
                foreach (var key in keys)
                    tags.Remove(key);
                break;
            case "unknown":
                tags[keys[0]] = "999";
                break;
            case "mixed":
                tags[keys[0]] = "Operating";
                break;
            case "foreign":
                tags["cash-flow.category.v1." + Guid.NewGuid()] = "Investing";
                break;
            case "version":
                tags[keys[0].Replace(".v1.", ".v2.")] = tags[keys[0]];
                tags.Remove(keys[0]);
                break;
            case "ungrouped":
                foreach (var key in tags.Keys.Where(key => key.StartsWith("cash-flow.group.")).ToArray())
                    tags.Remove(key);
                break;
        }
        var ledger = new Meridian.Ledger.Ledger();
        ledger.Post(new JournalEntry(entry.JournalEntryId, entry.Timestamp, entry.Description, entry.Lines,
            entry.Metadata with { Tags = tags }));

        var report = () => LedgerFinancialStatementBuilder.BuildForPeriod(ledger,
            CanonicalCashFlowTestData.Start, CanonicalCashFlowTestData.Start.AddYears(1));

        report.Should().Throw<LedgerValidationException>().WithMessage("*invalid cash-flow attribution*");
    }

    [Fact]
    public void SerializedReorderedActivity_RetainsCategoryAndRemapsItsReversal()
    {
        var source = Disposal();
        var metadata = JsonSerializer.Deserialize<JournalEntryMetadata>(JsonSerializer.Serialize(source.Metadata))!;
        var entry = new JournalEntry(source.JournalEntryId, source.Timestamp, source.Description,
            source.Lines.Reverse().ToArray(), metadata);
        var ledger = new Meridian.Ledger.Ledger();
        ledger.Post(entry);

        CanonicalCashFlowTestData.AssertReportAndReversal(ledger, entry, 100m);
    }

    [Fact]
    public void ClassifiedActivity_CannotHideABalancedPartialAccountScope()
    {
        var timestamp = CanonicalCashFlowTestData.Start.AddDays(1);
        var id = Guid.NewGuid();
        var entry = LedgerCashFlowAttribution.WithClassifiedActivity(new JournalEntry(id, timestamp, "two owners",
            [new(Guid.NewGuid(), id, timestamp, LedgerAccounts.CashAccount("a"), 100m, 0m, "two owners"),
             new(Guid.NewGuid(), id, timestamp, LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("AAPL"), "a"), 0m, 100m, "two owners"),
             new(Guid.NewGuid(), id, timestamp, LedgerAccounts.CashAccount("b"), 50m, 0m, "two owners"),
             new(Guid.NewGuid(), id, timestamp, LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("AAPL"), "b"), 0m, 50m, "two owners")]),
            LedgerCashFlowCategory.Investing, "disposal");
        var ledger = new Meridian.Ledger.Ledger();
        ledger.Post(entry);

        var report = () => LedgerFinancialStatementBuilder.BuildForPeriod(ledger,
            CanonicalCashFlowTestData.Start, timestamp, financialAccountId: "a");

        report.Should().Throw<LedgerValidationException>().WithMessage("*report scope*");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ClassifiedActivity_RetainsExactlyTheEvidenceOfGroupingThenClassifying(bool draftHasEarlierAttribution)
    {
        // A draft without earlier attribution is tagged in one step; the other case takes the
        // general path.
        // WithClassifiedActivity no longer materializes and validates the intermediate group-only
        // journal. The retained evidence must be identical to the two-step composition it replaced,
        // down to tag order, because posted journals are serialized into hash-chained journal logs.
        var timestamp = CanonicalCashFlowTestData.Start.AddDays(1);
        var id = Guid.NewGuid();
        var lines = new LedgerEntry[]
        {
            new(Guid.NewGuid(), id, timestamp, LedgerAccounts.CashAccount("a"), 100m, 0m, "sale"),
            new(Guid.NewGuid(), id, timestamp, LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("AAPL"), "a"), 0m, 90m, "sale"),
            new(Guid.NewGuid(), id, timestamp, LedgerAccounts.RealizedGain, 0m, 10m, "sale")
        };
        var draftTags = new Dictionary<string, string> { ["strategy.run"] = " run-1 " };
        if (draftHasEarlierAttribution)
        {
            draftTags["cash-flow.group.v1." + Guid.NewGuid()] = "stale";
            draftTags["cash-flow.category.v1." + Guid.NewGuid()] = "Investing";
        }

        draftTags["venue"] = "SIM";
        var draft = new JournalEntry(id, timestamp, "sale", lines, new JournalEntryMetadata(
            ActivityType: "Trade",
            Symbol: "AAPL",
            Tags: draftTags));

        var actual = LedgerCashFlowAttribution.WithClassifiedActivity(draft, LedgerCashFlowCategory.Investing, " sale ");
        var expected = GroupThenClassify(draft, " sale ");

        actual.Metadata.Tags!.ToArray().Should().Equal(expected.Metadata.Tags!.ToArray());
        actual.Metadata.Should().BeEquivalentTo(expected.Metadata);
        actual.Lines.Should().Equal(expected.Lines);
        actual.JournalEntryId.Should().Be(expected.JournalEntryId);
        actual.Timestamp.Should().Be(expected.Timestamp);
        actual.Description.Should().Be(expected.Description);

        var ledger = new Meridian.Ledger.Ledger();
        ledger.Post(actual);
        LedgerFinancialStatementBuilder.BuildForPeriod(ledger, CanonicalCashFlowTestData.Start, timestamp.AddDays(1))
            .Should().NotBeNull();
    }

    [Fact]
    public void ClassifiedActivity_StillRefusesAnUnbalancedOrBlankActivity()
    {
        var timestamp = CanonicalCashFlowTestData.Start.AddDays(1);
        var id = Guid.NewGuid();
        var draft = new JournalEntry(id, timestamp, "buy",
            [new(Guid.NewGuid(), id, timestamp, LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("AAPL"), "a"), 100m, 0m, "buy"),
             new(Guid.NewGuid(), id, timestamp, LedgerAccounts.CashAccount("a"), 0m, 100m, "buy")]);

        var blank = () => LedgerCashFlowAttribution.WithClassifiedActivity(draft, LedgerCashFlowCategory.Investing, " ");

        blank.Should().Throw<LedgerValidationException>().WithMessage("*invalid cash-flow attribution*");
    }

    /// <summary>The composition WithClassifiedActivity used before it skipped the intermediate journal.</summary>
    private static JournalEntry GroupThenClassify(JournalEntry draft, string activity)
    {
        var grouped = LedgerCashFlowAttribution.WithGroups(draft, Enumerable.Repeat(activity, draft.Lines.Count).ToArray());
        var tags = grouped.Metadata.Tags!.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var key in tags.Keys.Where(key => key.StartsWith("cash-flow.category.", StringComparison.OrdinalIgnoreCase)).ToArray())
            tags.Remove(key);
        foreach (var line in grouped.Lines)
        {
            var lineId = line.EntryId.ToString("D");
            var group = tags["cash-flow.group.v1." + lineId];
            tags.Remove("cash-flow.group.v1." + lineId);
            tags["cash-flow.group.v2." + lineId] = group;
            tags["cash-flow.category.v1." + lineId] = nameof(LedgerCashFlowCategory.Investing);
        }

        return new JournalEntry(grouped.JournalEntryId, grouped.Timestamp, grouped.Description, grouped.Lines,
            grouped.Metadata with { Tags = tags });
    }

    private static JournalEntry Disposal()
    {
        var projection = LedgerTaxLotReliefProjector.Project(new LedgerTaxLotReliefInput(LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("AAPL")),
            new(2026, 1, 2), 1m, 100m, LedgerTaxLotReliefMethod.Fifo,
            [new LedgerTaxLot("lot", new(2025, 1, 1), 1m, 110m) { UnitKind = SecurityLotUnitKind.Shares, Multiplier = 1m }]));
        return projection.ToJournalEntry(Guid.NewGuid(), CanonicalCashFlowTestData.Start.AddDays(1), "Disposal");
    }
}
