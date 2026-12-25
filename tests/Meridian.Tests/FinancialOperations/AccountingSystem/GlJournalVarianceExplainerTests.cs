using FluentAssertions;
using Meridian.Contracts.AccountingSystem;
using Meridian.FinancialOperations.AccountingSystem;
using Xunit;

namespace Meridian.Tests.FinancialOperations.AccountingSystem;

/// <summary>
/// Journal-level decomposition of external GL variances. Every expected amount is written by hand
/// from the synthetic journals; none is computed by the explainer under test.
/// </summary>
public sealed class GlJournalVarianceExplainerTests
{
    private static readonly DateOnly Start = new(2026, 3, 1);
    private static readonly DateOnly End = new(2026, 3, 31);

    private static AccountingSystemReconciliationRowDto Row(string account, decimal variance, string? externalCurrency = null, string? meridianCurrency = null) =>
        new($"gl-recon-{account}", account, account, "USD", AccountingSystemReconciliationStatusDto.Variance,
            0m, 0m, 0m, 0m, variance, "synthetic")
        {
            ExternalCurrency = externalCurrency,
            MeridianCurrency = meridianCurrency
        };

    private static AccountingSystemReconciliationSummaryDto Recon(params AccountingSystemReconciliationRowDto[] rows) =>
        new("recon-1", "import-1", "xero", "fund-1", Start, End, DateTimeOffset.UnixEpoch, 0, rows.Length,
            0m, 0m, 0m, 0m, false, "synthetic", rows, []);

    private static AccountingSystemJournalEntryDto External(string id, DateOnly date, params (string Account, decimal Debit, decimal Credit)[] lines) =>
        new(id, date, $"external {id}", "USD", lines.Sum(l => l.Debit), lines.Sum(l => l.Credit),
            lines.Select((l, i) => new AccountingSystemJournalLineDto($"{id}-{i}", $"ext-{l.Account}", l.Account, "line", l.Debit, l.Credit, "USD")).ToArray());

    private static GlVarianceMeridianJournal Meridian(string id, DateOnly date, string? link, params (string Account, decimal Debit, decimal Credit)[] lines) =>
        new(id, date, $"meridian {id}", lines.Select(l => new GlVarianceJournalLine(l.Account, l.Debit, l.Credit)).ToArray(), link);

    [Fact]
    public void MeridianJournalWithoutExternalCounterpart_ExplainsTheWholeVariance()
    {
        // Meridian booked 500 of audit fees that the external GL does not have: variance = 0 - 500.
        var result = GlJournalVarianceExplainer.Explain(new(
            Recon(Row("6100", -500m)),
            [],
            [Meridian("M-1", new DateOnly(2026, 3, 15), null, ("6100", 500m, 0m), ("2100", 0m, 500m)) with { PostingState = "Rejected" }]));

        var account = result.Accounts.Should().ContainSingle().Subject;
        account.Status.Should().Be(GlVarianceExplanationStatus.Explained);
        account.Residual.Should().Be(0m);
        var item = account.Items.Should().ContainSingle().Subject;
        item.Cause.Should().Be(GlVarianceCause.MissingInExternalGl);
        item.Effect.Should().Be(-500m);
        item.Detail.Should().Contain("Rejected");
        result.FullyExplained.Should().BeTrue();
    }

    [Fact]
    public void ManualExternalEntry_IsReportedAsExternalOnly()
    {
        var result = GlJournalVarianceExplainer.Explain(new(
            Recon(Row("6100", 120m)),
            [External("X-9", new DateOnly(2026, 3, 20), ("6100", 120m, 0m), ("1000", 0m, 120m))],
            []));

        var item = result.Accounts.Single().Items.Should().ContainSingle().Subject;
        item.Cause.Should().Be(GlVarianceCause.ExternalOnly);
        item.Effect.Should().Be(120m);
        item.ExternalJournalEntryId.Should().Be("X-9");
    }

    [Fact]
    public void ReceiptLinkedJournalWithDifferentAmount_IsAnAmountDifference()
    {
        // Meridian 1,000; external 1,010 on the same linked journal: effect 1,010 - 1,000 = 10.
        var result = GlJournalVarianceExplainer.Explain(new(
            Recon(Row("6200", 10m)),
            [External("X-1", new DateOnly(2026, 3, 10), ("6200", 1010m, 0m), ("1000", 0m, 1010m))],
            [Meridian("M-1", new DateOnly(2026, 3, 10), "X-1", ("6200", 1000m, 0m), ("1000", 0m, 1000m))]));

        var item = result.Accounts.Single().Items.Should().ContainSingle().Subject;
        item.Cause.Should().Be(GlVarianceCause.AmountDifference);
        item.Effect.Should().Be(10m);
        item.MeridianNet.Should().Be(1000m);
        item.ExternalNet.Should().Be(1010m);
    }

    [Fact]
    public void LinkedJournalBookedToAnotherAccount_IsAMappingDifferenceOnBothAccounts()
    {
        // Meridian books 300 to 6300; the external GL books the same journal to 6400.
        var result = GlJournalVarianceExplainer.Explain(new(
            Recon(Row("6300", -300m), Row("6400", 300m)),
            [External("X-2", new DateOnly(2026, 3, 5), ("6400", 300m, 0m), ("1000", 0m, 300m))],
            [Meridian("M-2", new DateOnly(2026, 3, 5), "X-2", ("6300", 300m, 0m), ("1000", 0m, 300m))]));

        result.Accounts.Should().HaveCount(2);
        result.Accounts.SelectMany(a => a.Items).Should().OnlyContain(i => i.Cause == GlVarianceCause.AccountMappingDifference);
        result.Accounts.Single(a => a.AccountKey == "6300").Items.Single().Effect.Should().Be(-300m);
        result.Accounts.Single(a => a.AccountKey == "6400").Items.Single().Effect.Should().Be(300m);
        result.FullyExplained.Should().BeTrue();
    }

    [Fact]
    public void UnlinkedEntryDatedAfterPeriodEnd_IsCutoffTiming()
    {
        // Meridian books 750 on 31 March; the external GL books the same amount on 2 April.
        var result = GlJournalVarianceExplainer.Explain(new(
            Recon(Row("2100", 750m)),
            [External("X-3", new DateOnly(2026, 4, 2), ("2100", 0m, 750m), ("6100", 750m, 0m))],
            [Meridian("M-3", new DateOnly(2026, 3, 31), null, ("2100", 0m, 750m), ("6100", 750m, 0m))]));

        var item = result.Accounts.Single().Items.Should().ContainSingle().Subject;
        item.Cause.Should().Be(GlVarianceCause.CutoffTiming);
        item.Effect.Should().Be(750m);
    }

    [Fact]
    public void MatchingUnlinkedJournals_AddNoItemAndLeaveTheResidualVisible()
    {
        // Journals agree, so a variance of 40 stays as residual (for example an opening-balance gap).
        var result = GlJournalVarianceExplainer.Explain(new(
            Recon(Row("1000", 40m)),
            [External("X-4", new DateOnly(2026, 3, 12), ("1000", 200m, 0m), ("4000", 0m, 200m))],
            [Meridian("M-4", new DateOnly(2026, 3, 12), null, ("1000", 200m, 0m), ("4000", 0m, 200m))]));

        var account = result.Accounts.Single();
        account.Items.Should().BeEmpty();
        account.Residual.Should().Be(40m);
        account.Status.Should().Be(GlVarianceExplanationStatus.PartiallyExplained);
        result.FullyExplained.Should().BeFalse();
    }

    [Fact]
    public void TwoEqualExternalCandidates_AreNotPairedByOrder()
    {
        // One Meridian 100 and two external 100s on the same date: no pairing is forced.
        var date = new DateOnly(2026, 3, 9);
        var result = GlJournalVarianceExplainer.Explain(new(
            Recon(Row("6500", 100m)),
            [External("X-5", date, ("6500", 100m, 0m)), External("X-6", date, ("6500", 100m, 0m))],
            [Meridian("M-5", date, null, ("6500", 100m, 0m))]));

        var items = result.Accounts.Single().Items;
        items.Should().Contain(i => i.Cause == GlVarianceCause.MissingInExternalGl && i.Effect == -100m);
        items.Where(i => i.Cause == GlVarianceCause.ExternalOnly).Should().HaveCount(2);
        result.Accounts.Single().Residual.Should().Be(0m);
    }

    [Fact]
    public void CurrencyMismatch_IsNotCompared()
    {
        var result = GlJournalVarianceExplainer.Explain(new(Recon(Row("1100", 5m, "EUR", "USD")), [], []));

        result.Accounts.Single().Status.Should().Be(GlVarianceExplanationStatus.NotComparable);
        result.Accounts.Single().Residual.Should().Be(5m);
    }

    [Fact]
    public void ExternalAccountKeysMap_ExternalCodesToReconciliationKeys()
    {
        var result = GlJournalVarianceExplainer.Explain(new(
            Recon(Row("6100", 80m)),
            [External("X-7", new DateOnly(2026, 3, 3), ("EXP-AUDIT", 80m, 0m))],
            [],
            new Dictionary<string, string> { ["ext-EXP-AUDIT"] = "6100" }));

        result.Accounts.Single().Items.Should().ContainSingle(i => i.Cause == GlVarianceCause.ExternalOnly && i.Effect == 80m);
    }

    [Fact]
    public void EqualAmountsWeeksApartInOnePeriod_AreNotPaired()
    {
        // A Meridian 250 on 2 March and an unrelated external 250 on 27 March stay separate items.
        var result = GlJournalVarianceExplainer.Explain(new(
            Recon(Row("6600", 0.01m)),
            [External("X-8", new DateOnly(2026, 3, 27), ("6600", 250m, 0m))],
            [Meridian("M-8", new DateOnly(2026, 3, 2), null, ("6600", 250m, 0m))]));

        var items = result.Accounts.Single().Items;
        items.Should().Contain(i => i.Cause == GlVarianceCause.MissingInExternalGl && i.MeridianJournalId == "M-8");
        items.Should().Contain(i => i.Cause == GlVarianceCause.ExternalOnly && i.ExternalJournalEntryId == "X-8");
    }

    [Fact]
    public void EqualAmountsAcrossTheBoundaryBeyondTheWindow_AreNotCutoff()
    {
        // Meridian 31 March and external 5 April with a 3-day window: 5 days apart, so no cutoff pairing.
        var result = GlJournalVarianceExplainer.Explain(new(
            Recon(Row("2100", 750m)),
            [External("X-9", new DateOnly(2026, 4, 5), ("2100", 0m, 750m))],
            [Meridian("M-9", new DateOnly(2026, 3, 31), null, ("2100", 0m, 750m))],
            CutoffWindowDays: 3));

        var item = result.Accounts.Single().Items.Should().ContainSingle().Subject;
        item.Cause.Should().Be(GlVarianceCause.MissingInExternalGl);
        item.Effect.Should().Be(750m);
    }
}
