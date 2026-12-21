using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Storage.Ledger;

/// <summary>
/// Per-line economic component lineage is part of what a posted journal is, but a journal posted before
/// the field existed carries none and is never attributed one after the fact.
/// </summary>
public sealed partial class RetainedPostingEquivalenceTests
{
    // Line 1 of BuildEntry is the 125.44 credit to Interest Income.
    private static JournalEconomicComponentLineage InterestLineage(string measuredBy = "event-supplied via rule:posting.loan-payment/v1")
        => new(AccountingEconomicComponents.LineageSchemaVersion,
            [new JournalLineEconomicComponent(1, AccountingEconomicComponents.Interest, IsDebit: false, 125.44m, measuredBy)]);

    [Fact]
    public void Matches_LegacyRetainedJournalWithoutLineage_ReplaysAgainstARebuildThatHasIt()
    {
        var retained = BuildRecord(BuildEntry(Guid.NewGuid(), Guid.NewGuid()));
        var candidate = BuildWrite(BuildEntry(Guid.NewGuid(), Guid.NewGuid(),
            metadata: value => value with { EconomicComponentLineage = InterestLineage() }));

        RetainedPostingEquivalence.Matches(retained, candidate, out var difference).Should().BeTrue(difference);
    }

    [Fact]
    public void Matches_SameLineage_IsAnExactReplay()
    {
        var retained = BuildRecord(BuildEntry(Guid.NewGuid(), Guid.NewGuid(),
            metadata: value => value with { EconomicComponentLineage = InterestLineage() }));
        var candidate = BuildWrite(BuildEntry(Guid.NewGuid(), Guid.NewGuid(),
            metadata: value => value with { EconomicComponentLineage = InterestLineage() }));

        RetainedPostingEquivalence.Matches(retained, candidate, out var difference).Should().BeTrue(difference);
    }

    [Theory]
    [InlineData("changed-source")]
    [InlineData("dropped")]
    public void Matches_ChangedOrDroppedLineage_IsAConflict(string change)
    {
        var retained = BuildRecord(BuildEntry(Guid.NewGuid(), Guid.NewGuid(),
            metadata: value => value with { EconomicComponentLineage = InterestLineage() }));
        var candidate = BuildWrite(BuildEntry(Guid.NewGuid(), Guid.NewGuid(),
            metadata: value => value with
            {
                EconomicComponentLineage = change == "dropped" ? null : InterestLineage("bond-settlement-consideration:v2 via rule:x/v1")
            }));

        RetainedPostingEquivalence.Matches(retained, candidate, out var difference).Should().BeFalse();
        difference.Should().Be("economic component lineage");
    }

    [Fact]
    public void NormalizeAndValidate_AcceptsLineageThatDescribesTheJournal()
    {
        var write = BuildWrite(BuildEntry(Guid.NewGuid(), Guid.NewGuid(),
            metadata: value => value with { EconomicComponentLineage = InterestLineage() }));

        var act = () => AccountingPostingCommandValidator.NormalizeAndValidate(write);

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData("amount")]
    [InlineData("side")]
    [InlineData("index")]
    [InlineData("duplicate-index")]
    [InlineData("component")]
    [InlineData("version")]
    [InlineData("empty")]
    [InlineData("measured-by")]
    public void NormalizeAndValidate_RefusesLineageThatDoesNotDescribeTheJournal(string fault)
    {
        var good = new JournalLineEconomicComponent(1, AccountingEconomicComponents.Interest, false, 125.44m, "event-supplied");
        JournalEconomicComponentLineage lineage = fault switch
        {
            "amount" => new(1, [good with { Amount = 125.45m }]),
            "side" => new(1, [good with { IsDebit = true }]),
            "index" => new(1, [good with { LineIndex = 2 }]),
            "duplicate-index" => new(1, [good, good with { ComponentId = AccountingEconomicComponents.AccruedInterest }]),
            "component" => new(1, [good with { ComponentId = "component.dividend" }]),
            "version" => new(2, [good]),
            "empty" => new(1, []),
            _ => new(1, [good with { MeasuredBy = " " }]),
        };
        var write = BuildWrite(BuildEntry(Guid.NewGuid(), Guid.NewGuid(),
            metadata: value => value with { EconomicComponentLineage = lineage }));

        var act = () => AccountingPostingCommandValidator.NormalizeAndValidate(write);

        act.Should().Throw<LedgerValidationException>().WithMessage("*lineage*");
    }

    [Fact]
    public void Lineage_OnATranslatedLine_IsCheckedAgainstTheTransactionAmount()
    {
        // 100 EUR translated at 1.1 books 110 USD; the component was measured as 100 EUR.
        var entry = BuildEntry(Guid.NewGuid(), Guid.NewGuid(), amount: 110m, currency: Currency("EUR", 1.1m, 100m));
        var lineage = new JournalEconomicComponentLineage(1,
            [new JournalLineEconomicComponent(0, AccountingEconomicComponents.AccruedInterest, true, 100m, "event-supplied")]);

        var act = () => lineage.Validate(entry.Lines);

        act.Should().NotThrow();
    }

    [Fact]
    public void Lineage_RoundTripsThroughJournalMetadataJson_AndIsOmittedWhenAbsent()
    {
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var withLineage = new JournalEntryMetadata { EconomicComponentLineage = InterestLineage() };

        var json = System.Text.Json.JsonSerializer.Serialize(withLineage, options);
        var restored = System.Text.Json.JsonSerializer.Deserialize<JournalEntryMetadata>(json, options)!;

        restored.EconomicComponentLineage!.SchemaVersion.Should().Be(1);
        restored.EconomicComponentLineage.Lines.Should().Equal(InterestLineage().Lines);
        System.Text.Json.JsonSerializer.Serialize(new JournalEntryMetadata(), options).Should().NotContain("economicComponentLineage");
    }
}
