using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

/// <summary>
/// A posted capital call whose published report pack shares the host with other funds and tenants.
/// </summary>
public sealed partial class AccountingConfigurationServiceTests
{
    private const string ScopedFundEventId = "fund-event:fund-alpha:capital-call:scoped";
    private static readonly DateTimeOffset ScopedPostedAt = new(2026, 6, 30, 17, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task PrivateCapitalActivity_KeepsFundReportPack_WhenOtherFundsHoldTheNewestTwoHundred()
    {
        var owned = ScopedReportPack("fund-alpha", "tenant-alpha", "company-alpha", ScopedPostedAt);
        var newer = Enumerable.Range(1, 200)
            .Select(i => ScopedReportPack($"fund-other-{i}", "tenant-beta", "company-beta", ScopedPostedAt.AddMinutes(i)));
        var workflow = new ReportPackWorkflowService(new StaticReportPackWorkflowRecordStore([owned, .. newer]));
        workflow.ListRecords(200).Should().NotContain(
            record => record.ReportId == owned.ReportId,
            "the fixture must reproduce the crowding-out that a pre-filter cap causes");
        var (service, ledgerBookId) = await CreateScopedWorkbenchAsync(workflow);

        foreach (var activity in await ReadScopedActivityAsync(service, ledgerBookId, "tenant-alpha", "company-alpha"))
        {
            activity.PublishedReportOutputCount.Should().Be(1);
            activity.ReportOutputs.Should().ContainSingle().Which.ReportPackId.Should().Be(owned.ReportId.ToString("D"));
        }
    }

    [Theory]
    [InlineData("tenant-beta", "company-alpha")]
    [InlineData("tenant-alpha", "company-beta")]
    [InlineData(null, null)]
    public async Task PrivateCapitalActivity_HidesReportPackOutsideTheCallerScope_WhenFundIdsMatch(
        string? packTenantId,
        string? packCompanyId)
    {
        var foreign = ScopedReportPack("fund-alpha", packTenantId, packCompanyId, ScopedPostedAt);
        var (service, ledgerBookId) = await CreateScopedWorkbenchAsync(
            new ReportPackWorkflowService(new StaticReportPackWorkflowRecordStore(foreign)));

        foreach (var activity in await ReadScopedActivityAsync(service, ledgerBookId, "tenant-alpha", "company-alpha"))
        {
            activity.PostedFundEventCount.Should().Be(1);
            activity.PublishedReportOutputCount.Should().Be(0);
            activity.ReportOutputs.Should().NotContain(output => output.ReportPackId == foreign.ReportId.ToString("D"));
        }
    }

    private static async Task<IReadOnlyList<PrivateCapitalActivityProjectionDto>> ReadScopedActivityAsync(
        ManualJournalEntryWorkbenchService service,
        Guid ledgerBookId,
        string tenantId,
        string companyId)
    {
        var workbench = await service.GetWorkbenchAsync(
            "fund-alpha", ledgerBookId, tenantId: tenantId, companyId: companyId);
        var activity = await service.GetPrivateCapitalActivityAsync(
            "fund-alpha", ledgerBookId, tenantId: tenantId, companyId: companyId);
        return [workbench.PrivateCapitalActivity!, activity];
    }

    private static async Task<(ManualJournalEntryWorkbenchService Service, Guid LedgerBookId)> CreateScopedWorkbenchAsync(
        ReportPackWorkflowService workflow)
    {
        var configuration = CreateService();
        await SeedBalancedConfigurationAsync(configuration);
        var ledgerBookId = Guid.NewGuid();
        var periodId = Guid.NewGuid();
        var journalEntryId = Guid.NewGuid();
        const string description = "Posted Fund Alpha capital call";
        var journal = new JournalEntry(
            journalEntryId,
            ScopedPostedAt,
            description,
            [
                new LedgerEntry(Guid.NewGuid(), journalEntryId, ScopedPostedAt,
                    new LedgerAccount("Cash", LedgerAccountType.Asset), 250000m, 0m, description),
                new LedgerEntry(Guid.NewGuid(), journalEntryId, ScopedPostedAt,
                    new LedgerAccount("Capital Contributions", LedgerAccountType.Equity), 0m, 250000m, description)
            ],
            new JournalEntryMetadata(
                ActivityType: "CapitalCall",
                EffectiveDate: new DateOnly(2026, 6, 30),
                FundEventId: ScopedFundEventId,
                FundEventType: "CapitalCall",
                CapitalAccountId: "capital-account:fund-alpha:lp-1",
                InvestorId: "investor:lp-1",
                Tags: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["tenantId"] = "tenant-alpha",
                    ["companyId"] = "company-alpha"
                }));
        var journalStore = new PostedPrivateCapitalLedgerJournalStore(
            new LedgerBookRecord(ledgerBookId, "fund-alpha", Guid.NewGuid(), FundStructureNodeKindDto.Fund,
                "Fund Alpha GAAP book", "USD", ScopedPostedAt, ScopedPostedAt),
            new LedgerAccountingPeriod(periodId, ledgerBookId, 2026, 6, "2026-06", new DateOnly(2026, 6, 1),
                new DateOnly(2026, 6, 30), "Closed", ScopedPostedAt, ScopedPostedAt, 1),
            new LedgerJournalEntryRecord(journal, Guid.NewGuid(), periodId, CommandId: null, CorrelationId: null,
                GlobalSequence: 1, CreatedAt: ScopedPostedAt));
        return (CreateManualJournalEntryWorkbenchService(configuration, journalStore, workflow), ledgerBookId);
    }

    private static ReportPackWorkflowRecordDto ScopedReportPack(
        string fundProfileId,
        string? tenantId,
        string? companyId,
        DateTimeOffset updatedAt) =>
        new(
            Guid.NewGuid(),
            fundProfileId,
            "capital-account:fund-alpha:lp-1",
            "2026-06",
            new VersionedReportTemplateIdDto("CapitalAccountStatement", 1),
            ReportPackWorkflowStateDto.Published,
            1,
            updatedAt,
            "controller",
            updatedAt,
            [],
            null,
            LineProvenance:
            [
                new ReportPackLineProvenanceDto("capital-account.contribution", "ledger", ScopedFundEventId, "ledger-evidence-1")
            ],
            TenantId: tenantId,
            CompanyId: companyId);
}
