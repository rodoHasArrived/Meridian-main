using FluentAssertions;
using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.Ledger;
using Meridian.DataIntegration.AccountingSystem.Fixtures;
using Meridian.DataIntegration.AccountingSystem.QuickBooks;
using Meridian.FinancialOperations.AccountingSystem;
using Meridian.Ledger;
using Meridian.ProviderSdk.AccountingSystem;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Ui;

public sealed class ExternalGlReviewCoverageTests
{
    [Theory]
    [InlineData("quickbooks-fixture")]
    [InlineData("xero-fixture")]
    [InlineData("netsuite-fixture")]
    public async Task SampleChartsRemainReviewableButCannotAuthorizeCloseOrTransfers(string provider)
    {
        using var f = new ExternalGlReviewFixture();
        var period = f.Period(1);
        var scope = f.Scope with { ProviderId = provider };
        IAccountingSystemProvider adapter = provider switch
        {
            "quickbooks-fixture" => new QuickBooksFixtureAccountingProvider(),
            "xero-fixture" => new XeroFixtureAccountingProvider(),
            _ => new NetSuiteFixtureAccountingProvider()
        };
        var store = f.RetainedState();
        var integration = new AccountingSystemIntegrationService([adapter], f.Ledger, stateStore: store);
        var service = new ExternalGlReviewService(integration, store, f.Ledger);
        var sample = await integration.ImportAsync(f.Provider.Request(scope) with { ProviderId = provider });
        var selected = integration.ReviewHistory(scope).Revisions.Single();
        var accounts = sample.ChartAccounts.Where(a => a.IsActive && a.Currency == "USD").ToArray();
        var draft = new ExternalGlPolicyDraftDto("Demo", selected.RevisionId, period.StartDate, period.EndDate, true,
            [new("Cash", accounts.First().ExternalAccountId), new("Capital", accounts.Last().ExternalAccountId)], []);
        var require = () => service.DraftAsync(scope, draft, "maker");
        await require.Should().ThrowAsync<ArgumentException>().WithMessage("*journal completeness*");
        var optional = await service.DraftAsync(scope, draft with { RequiredForClose = false }, "maker");
        await service.CertifyAsync(scope, new(optional.PolicyId, "approval"), "checker");
        var run = await service.StartAsync(scope, new("sample", [new(period.PeriodId, selected.RevisionId)]), "maker");
        run.Periods.Single().Comparison!.Issues.Should().Contain("JournalPopulationUnavailable");
        var transfer = () => service.PrepareExportAsync(scope, new(run.RunId, period.PeriodId,
            [f.Journals[period.PeriodId].Single().Entry.JournalEntryId], ["support"]), "maker");
        await transfer.Should().ThrowAsync<InvalidOperationException>().WithMessage("*connected ledger*");
    }

    [Theory]
    [InlineData(AccountingBasisKindDto.Cash)]
    [InlineData(AccountingBasisKindDto.Tax)]
    [InlineData(AccountingBasisKindDto.Statutory)]
    public async Task AccrualCoverageCannotAttestAnIncompatibleBookEvenWhenTheAmountsAgree(AccountingBasisKindDto basis)
    {
        using var f = new ExternalGlReviewFixture();
        var period = f.Period(1);
        var draft = await f.DraftRequestAsync();
        var submitted = await f.Review.DraftAsync(f.Scope, draft, "maker");
        f.Book = f.Book with { AccountingBasis = basis };
        var require = () => f.Review.DraftAsync(f.Scope, draft, "maker");
        await require.Should().ThrowAsync<ArgumentException>().WithMessage("*accrual*");
        var certify = () => f.Review.CertifyAsync(f.Scope, new(submitted.PolicyId, "signed"), "checker");
        await certify.Should().ThrowAsync<ArgumentException>().WithMessage("*accrual*");
        var optional = await f.Review.DraftAsync(f.Scope, draft with { RequiredForClose = false }, "maker");
        await f.Review.CertifyAsync(f.Scope, new(optional.PolicyId, "signed"), "checker");
        var run = await f.Review.StartAsync(f.Scope, new("basis", [new(period.PeriodId, draft.ChartRevisionId)]), "maker");
        run.Periods.Single().Comparison!.Issues.Should().Contain("IncompatibleAccountingBasis");
    }

    [Fact]
    public async Task ChangedReaderCannotPassAMandatoryControlJustBecauseItsJournalTotalsMatch()
    {
        using var f = new ExternalGlReviewFixture();
        var period = f.Period(1);
        var draft = await f.DraftRequestAsync();
        await f.CertifyAsync(draft);
        f.Provider.ProvideCoverage = false;
        var run = await f.Review.StartAsync(f.Scope, new("stale", [new(period.PeriodId, FetchProvider: true)]), "maker");
        var comparison = run.Periods.Single().Comparison!;
        comparison.Issues.Should().Contain("JournalPopulationUnavailable");
        comparison.IsReconciled.Should().BeFalse();
        var result = await f.Restart().EvaluateAsync(new(f.Scope.FundProfileId, f.Scope.LedgerBookId, Guid.NewGuid(),
            "fund", period.PeriodId.ToString("D")), "tenant", "company", default);
        result!.Status.Should().Be("Blocked");
    }

    [Theory]
    [InlineData("West", false)]
    [InlineData("East", true)]
    public async Task TransferMustClearEveryAccountAndDimensionBeforeApproval(string observed, bool permitted)
    {
        using var f = new ExternalGlReviewFixture();
        var period = f.Period(1);
        LedgerJournalEntryRecord Entry(decimal amount, string costCenter, int sequence)
        {
            var record = ExternalGlReviewFixture.Entry(period, amount, "Cash", "Capital", sequence);
            var entry = record.Entry;
            var lines = entry.Lines.Select(l => new LedgerEntry(l.EntryId, l.JournalEntryId, l.Timestamp,
                l.Account, l.Debit, l.Credit, l.Description, new(CostCenterId: costCenter))).ToArray();
            return record with { Entry = new(entry.JournalEntryId, entry.Timestamp, entry.Description, lines, entry.Metadata) };
        }

        var west = Entry(50m, "West", 2);
        f.Journals[period.PeriodId] = [Entry(100m, "East", 1), west];
        f.Provider.Amount = 100m;
        f.Provider.Transform = source => source with
        {
            JournalEntries = source.JournalEntries.Select(j => j with
            {
                Lines = j.Lines.Select(l => l with { ProviderDimensions = new Dictionary<string, string> { ["Class"] = observed } }).ToArray()
            }).ToArray()
        };
        DimensionMappingProfileDto Rule(string region) => new(region, region, f.Scope.ProviderId, new(CostCenterId: region),
            new(ExternalGlDimensions: new Dictionary<string, string> { ["class"] = region }));
        var draft = await f.DraftRequestAsync();
        await f.CertifyAsync(draft with { Dimensions = [Rule("East"), Rule("West")] });
        var run = await f.Review.StartAsync(f.Scope, new("dimensions", [new(period.PeriodId, draft.ChartRevisionId)]), "maker");
        var prepare = () => f.Review.PrepareExportAsync(f.Scope, new(run.RunId, period.PeriodId,
            [west.Entry.JournalEntryId], ["support"]), "maker");
        if (permitted)
        {
            var approved = await ExternalGlReviewTransferTests.ApproveAsync(f, await prepare());
            (await f.Restart().DownloadAsync(f.Scope, approved.PackageId)).Should().NotBeEmpty();
        }
        else
        {
            await prepare.Should().ThrowAsync<InvalidOperationException>().WithMessage("*dimension*");
            f.Review.ListTransfers(f.Scope).Should().BeEmpty();
        }
    }
}
