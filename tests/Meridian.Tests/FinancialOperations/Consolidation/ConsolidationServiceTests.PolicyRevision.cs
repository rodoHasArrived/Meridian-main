using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Consolidation;
using Meridian.Storage.Ledger;
using NSubstitute;

namespace Meridian.Tests.FinancialOperations.Consolidation;

public sealed partial class ConsolidationServiceTests
{
    /// <summary>
    /// The elimination book was revised from consolidation-v1/w10-v1 to the governed w10-v2 policy. An
    /// elimination dated before the revision must be computed and stamped under w10-v1 (the policy the
    /// posting workbench stamps for that accounting date), never computed under w10-v2 and labelled w10-v1.
    /// </summary>
    [Theory]
    [InlineData(2026, 7, 1, "consolidation-v1", "w10-v1")]
    [InlineData(2026, 6, 1, "governed-test", "w10-v2")]
    public async Task BackDatedElimination_IsComputedAndStampedUnderThePolicyInForceOnItsDate(
        int year, int month, int day, string expectedPolicyId, string expectedVersion)
    {
        var (fixture, service, _) = await ConsolidationGovernedServiceTests.Governed(version: "w10-v2");
        var book = (await fixture.Store.GetLedgerBookAsync(Fixture.OverlayBookId))!;
        LedgerBookIdentityRevisionRecord[] revisions =
        [
            new(book.LedgerBookId, 1, LedgerBookIdentityChangeKind.Created, book.FundProfileId, book.FundStructureNodeId,
                book.FundStructureNodeKind, "USD", AccountingBasisKindDto.Primary, "consolidation-v1", "w10-v1", null, null, 0, Fixture.Time),
            new(book.LedgerBookId, 2, LedgerBookIdentityChangeKind.PolicyRevised, book.FundProfileId, book.FundStructureNodeId,
                book.FundStructureNodeKind, "USD", AccountingBasisKindDto.Primary, "governed-test", "w10-v2",
                "consolidation-v1", "w10-v1", 3, Fixture.Time)
            { EffectiveFrom = new DateOnly(year, month, day), RevisedBy = "fund-controller", Reason = "Adopt governed mapping" }
        ];
        ((ILedgerBookIdentityHistory)fixture.Store).ListLedgerBookIdentityRevisionsAsync(book.LedgerBookId, Arg.Any<CancellationToken>())
            .Returns(revisions);

        var calculation = await service.CalculateAsync(new ConsolidationRequestDto(Fixture.OrganizationId, Fixture.RootId,
            Fixture.OverlayBookId, Fixture.PeriodId, Fixture.Date));
        var draft = Assert.IsType<ManualJournalEntryDraftDto>(
            await service.BuildDraftAsync(calculation, "maker", "tenant-test", "company-test"));

        // The workbench stamps the policy in force on the draft's accounting date.
        var stamped = LedgerBookPolicyRevisionRules.InForceBook(book, revisions, draft.AccountingDate);
        Assert.Equal(expectedPolicyId, stamped.AccountingPolicyId);
        Assert.Equal(expectedVersion, stamped.AccountingPolicyVersion);

        // Methodology, evidence and draft policy agree with that stamp.
        Assert.Equal(stamped.AccountingPolicyId, calculation.Policy.PolicyId);
        Assert.Equal(stamped.AccountingPolicyVersion, calculation.Policy.Version);
        Assert.Equal(stamped.AccountingPolicyVersion, calculation.Evidence.RuleVersion);
        Assert.Equal(stamped.AccountingPolicyId, calculation.Book.AccountingPolicyId);
        Assert.Equal(stamped.AccountingPolicyVersion, calculation.Book.AccountingPolicyVersion);
        if (expectedVersion == "w10-v1")
            Assert.DoesNotContain(calculation.ProposedLines, line => line.AccountPath == "Assets:Related Due From");
        else
            Assert.Contains(calculation.ProposedLines, line => line.AccountPath == "Assets:Related Due From");
        await service.ValidateCurrentAsync(draft);
    }
}
