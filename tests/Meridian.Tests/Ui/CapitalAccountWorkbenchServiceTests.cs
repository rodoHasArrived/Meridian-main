using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

public sealed class CapitalAccountWorkbenchServiceTests
{
    [Fact]
    public async Task GetWorkbenchAsync_SubmittedFundEvents_TraceNativeCurrencyActivityToUnpostedRecords()
    {
        var day = new DateOnly(2026, 6, 30);
        var recorded = new DateTimeOffset(2026, 6, 30, 12, 0, 0, TimeSpan.Zero);
        ManualJournalEntryDraftDto Draft(int number, ManualJournalEntryTypeDto type, string currency, decimal amount)
        {
            var eventId = $"fund-event:{4 - number}";
            var updated = recorded.AddMinutes(number);
            return new ManualJournalEntryDraftDto(
                new Guid(number, 0, 0, new byte[8]), ManualJournalEntryStatusDto.Submitted, "fund-alpha", null,
                AccountingBasisKindDto.Primary, day, "2026-06", null, null, currency, eventId,
                "synthetic-operator", recorded, updated, 1, [], [$"vault://synthetic/{number}"], [],
                TotalDebits: amount, TotalCredits: amount, EntryType: type,
                TreasuryContext: new TreasuryLedgerContextDto(day, eventId, eventId, type.ToString(), "account-a", "investor-a"));
        }

        var activity = PrivateCapitalActivityProjectionBuilder.Build(new PrivateCapitalActivityProjectionInput(
            "fund-alpha", null,
            [
                Draft(1, ManualJournalEntryTypeDto.Subscription, "USD", 10000m),
                Draft(2, ManualJournalEntryTypeDto.Redemption, "USD", 2500m),
                Draft(3, ManualJournalEntryTypeDto.Subscription, "EUR", 3000m)
            ], [], [], null));
        var source = new StubManualJournalEntryWorkbenchService(activity);
        var service = new CapitalAccountWorkbenchService(source);

        var all = await service.GetWorkbenchAsync("fund-alpha", tenantId: "synthetic-tenant", companyId: "synthetic-company");

        source.RequestedScope.Should().Be(("synthetic-tenant", "synthetic-company"));

        all.CurrencySummaries.Select(summary => summary.NetCapitalActivity).Should().Equal(3000m, 7500m);
        all.NetCapitalActivity.Should().BeNull();
        var usd = await service.GetWorkbenchAsync("fund-alpha", capitalAccountId: "account-a", currency: "USD");
        var account = usd.InvestorAccounts.Should().ContainSingle().Subject;
        account.FundEventCount.Should().Be(2);
        account.PostedFundEventCount.Should().Be(0);
        account.SubledgerEntries.Select(entry => entry.FundEventId).Should().Equal("fund-event:3", "fund-event:2");
        account.SubledgerEntries.Select(entry => entry.RunningNetActivity).Should().Equal(10000m, 7500m);
        var summary = usd.CurrencySummaries.Should().ContainSingle().Subject;
        summary.OpeningNetActivity.Should().Be(0m);
        summary.EndingNetActivity.Should().Be(7500m);
        summary.UnreconciledAccountCount.Should().Be(0);
        usd.NetCapitalActivity.Should().Be(7500m);
    }

    [Fact]
    public async Task GetWorkbenchAsync_MultipleCurrencies_ReconcilesEachAccountBeforeSummarizingByCurrency()
    {
        var activity = BuildActivity(BuildPublishedReportOutput());
        var seed = activity.CapitalAccountSubledgers.Single();
        PrivateCapitalCapitalAccountSubledgerDto Row(string id, string currency, decimal opening, decimal net, decimal ending)
            => seed with
            {
                CapitalAccountId = id,
                InvestorId = "synthetic-investor",
                Currency = currency,
                OpeningNetActivity = opening,
                NetCapitalActivity = net,
                EndingNetActivity = ending,
                FundEventRecords = [],
                ReportOutputs = [],
                EvidenceCategories = [],
                LedgerImpacts = [],
                SubledgerEntries = []
            };

        activity = activity with
        {
            CapitalAccountSubledgers =
            [
                Row("account-a", "USD", 1000m, 250m, 1251m),
                Row("account-b", "EUR", 800m, -100m, 700m),
                Row("account-c", "usd", 350m, -50m, 299m)
            ]
        };
        var service = new CapitalAccountWorkbenchService(new StubManualJournalEntryWorkbenchService(activity));

        var all = await service.GetWorkbenchAsync("fund-alpha", investorId: "synthetic-investor");

        all.NetCapitalActivity.Should().BeNull();
        all.Currency.Should().BeNull();
        all.WorkbenchRoute.Should().NotContain("currency=");
        all.CurrencySummaries.Select(row => row.Currency).Should().Equal("EUR", "USD");
        var usd = all.CurrencySummaries.Single(row => row.Currency == "USD");
        usd.InvestorAccountCount.Should().Be(2);
        usd.OpeningNetActivity.Should().Be(1350m);
        usd.NetCapitalActivity.Should().Be(200m);
        usd.EndingNetActivity.Should().Be(1550m);
        usd.RollForwardDifference.Should().Be(0m);
        usd.UnreconciledAccountCount.Should().Be(2);
        all.ValidationIssues.Should().Contain(issue => issue.Code == "capital-account-roll-forward-difference");
        usd.WorkbenchRoute.Should().Contain("currency=USD").And.Contain("investorId=synthetic-investor");

        var european = await service.GetWorkbenchAsync("fund-alpha", investorId: "synthetic-investor", currency: "eur");

        european.NetCapitalActivity.Should().Be(-100m);
        european.Currency.Should().Be("EUR");
        european.InvestorAccounts.Should().ContainSingle().Which.CapitalAccountId.Should().Be("account-b");
        var euro = european.CurrencySummaries.Should().ContainSingle().Subject;
        euro.EndingNetActivity.Should().Be(700m);
        euro.UnreconciledAccountCount.Should().Be(0);
        euro.WorkbenchRoute.Should().Be(european.WorkbenchRoute);
    }

    [Theory]
    [InlineData("10.000001", 0)]
    [InlineData("9.999999", 0)]
    [InlineData("10.000002", 1)]
    [InlineData("9.999998", 1)]
    public async Task GetWorkbenchAsync_ObservedZeroActivity_PreservesResidualAtLedgerTolerance(string endingValue, int expectedExceptions)
    {
        var activity = BuildActivity(BuildPublishedReportOutput());
        var ending = decimal.Parse(endingValue, System.Globalization.CultureInfo.InvariantCulture);
        var row = activity.CapitalAccountSubledgers.Single() with
        {
            OpeningNetActivity = 10m,
            NetCapitalActivity = 0m,
            EndingNetActivity = ending
        };
        var source = new StubManualJournalEntryWorkbenchService(activity with { CapitalAccountSubledgers = [row] });

        var result = await new CapitalAccountWorkbenchService(source).GetWorkbenchAsync("fund-alpha");

        result.NetCapitalActivity.Should().Be(0m);
        var summary = result.CurrencySummaries.Should().ContainSingle().Subject;
        summary.RollForwardDifference.Should().Be(ending - 10m);
        summary.UnreconciledAccountCount.Should().Be(expectedExceptions);
    }

    [Fact]
    public async Task GetWorkbenchAsync_MissingCurrencyOnOneSubledger_PreservesKnownTotalsAndFlagsUnknownScope()
    {
        var activity = BuildActivity(BuildPublishedReportOutput());
        var known = activity.CapitalAccountSubledgers.Single();
        var unknown = known with { Currency = "", CapitalAccountId = "unclassified" };
        var source = new StubManualJournalEntryWorkbenchService(activity with { CapitalAccountSubledgers = [known, unknown] });

        var result = await new CapitalAccountWorkbenchService(source).GetWorkbenchAsync("fund-alpha");

        result.NetCapitalActivity.Should().BeNull();
        result.CurrencySummaries.Should().ContainSingle().Which.NetCapitalActivity.Should().Be(125m);
        result.InvestorAccounts.Should().HaveCount(2);
        result.ValidationIssues.Should().Contain(issue => issue.Code == "capital-account-missing-currency");
    }

    [Fact]
    public async Task GetWorkbenchAsync_WhenReportPackWasRestated_ProjectsStatementLineageAndAuditDrillThrough()
    {
        var workflow = new ReportPackWorkflowService();
        var created = workflow.Create(
            "fund-alpha",
            "capital-account:fund-alpha:lp-1",
            "2026-06",
            new VersionedReportTemplateIdDto("capital-account-statement", 1),
            "controller",
            [
                new ReportPackLineProvenanceDto(
                    "capital-account-ending",
                    "ledger",
                    "ledger-line-1",
                    "evidence-ledger-1",
                    LedgerEntryId: "ledger-line-1",
                    ReconciliationCaseId: "reconciliation-case-1",
                    ReportValue: "100.00",
                    ProviderEventId: "provider-event-1",
                    SecurityMasterId: "security-1",
                    ReconciliationOutcome: "matched",
                    ApprovalId: "approval-lp-1")
            ]);
        var validated = workflow.Transition(created.ReportId, ReportPackWorkflowStateDto.Validated, "validator", "validator");
        var pending = workflow.Transition(validated.ReportId, ReportPackWorkflowStateDto.PendingApproval, "validator", "validator");
        var approved = workflow.Transition(pending.ReportId, ReportPackWorkflowStateDto.Approved, "approver", "approver");
        var published = workflow.Publish(
            approved.ReportId,
            "publisher",
            "publisher",
            "publisher",
            "hash-restated",
            "manifest-restated",
            "/evidence/report-packs/manifest-restated.json",
            [
                new ReportPackEvidenceLinkDto("evidence-published", "Published support", "/evidence/report-pack/published", "ReportPack"),
                new ReportPackEvidenceLinkDto("evidence-ledger-1", "Line evidence", "/evidence/ledger-line-1", "Ledger"),
                new ReportPackEvidenceLinkDto("ledger-line-1", "Ledger entry", "/ledger/ledger-line-1", "Ledger"),
                new ReportPackEvidenceLinkDto("reconciliation-case-1", "Reconciliation case", "/reconciliation/reconciliation-case-1", "Reconciliation"),
                new ReportPackEvidenceLinkDto("provider-event-1", "Provider event", "/provider-events/provider-event-1", "Provider"),
                new ReportPackEvidenceLinkDto("security-1", "Security Master definition", "/security-master/security-1", "SecurityMaster"),
                new ReportPackEvidenceLinkDto("approval-lp-1", "Approval", "/approvals/approval-lp-1", "Approvals")
            ]);
        var restated = workflow.Restate(
            published.ReportId,
            "approver",
            "approver",
            "capital-account-correction",
            "audit-partner",
            Guid.NewGuid(),
            [new ReportPackChangedLineDto(
                "capital-account-ending",
                "100.00",
                "125.00",
                [new ReportPackEvidenceLinkDto("evidence-restatement", "Restatement support", "/evidence/report-pack/restatement", "ReportPack")])]);
        var reportOutput = new PrivateCapitalReportOutputDto(
            "report-output:fund-alpha:lp-1:statement",
            "CapitalAccountStatement",
            "LP 1 Capital Account Statement",
            "/reporting/report-packs/lp-1",
            "fund-event:fund-alpha:capital-call",
            "CapitalCall",
            "capital-account:fund-alpha:lp-1",
            "investor:lp-1",
            ManualJournalEntryStatusDto.Approved,
            new DateOnly(2026, 6, 30),
            "USD",
            125m,
            1,
            ["/evidence/report-pack/published"],
            true,
            [],
            IsPublished: true,
            ReportPackId: restated.ReportId.ToString("D"),
            ReportWorkflowState: restated.State.ToString(),
            PublicationManifestId: "manifest-from-output",
            RetainedManifestPath: "/evidence/report-packs/manifest-from-output.json",
            PublicationEvidenceHash: "hash-from-output",
            PublishedAtUtc: new DateTimeOffset(2026, 6, 30, 17, 0, 0, TimeSpan.Zero),
            PublishedBy: "publisher",
            ReportLineProvenanceCount: 1,
            ReportOutputRoute: "/api/ledger/private-capital/report-output?reportOutputId=report-output%3Afund-alpha%3Alp-1%3Astatement",
            EvidenceRoute: "/api/workstation/evidence/subjects/private-capital-fund-event/fund-event%3Afund-alpha%3Acapital-call/packet",
            CapitalAccountSubledgerRoute: "/api/ledger/private-capital/capital-account-subledger?capitalAccountId=capital-account%3Afund-alpha%3Alp-1");
        var activity = BuildActivity(reportOutput);
        var service = new CapitalAccountWorkbenchService(new StubManualJournalEntryWorkbenchService(activity), workflow);

        var workbench = await service.GetWorkbenchAsync("fund-alpha");

        var allocationRule = workbench.AllocationRules.Should().ContainSingle(item => item.CategoryId == "report-output").Subject;
        allocationRule.RuleVersion.Should().Be("report-output:projection:1.1.1.1");
        allocationRule.EffectiveFrom.Should().Be(new DateOnly(2026, 6, 30));
        allocationRule.EffectiveTo.Should().Be(new DateOnly(2026, 6, 30));
        allocationRule.Formula.Should().Be("all(report_output.is_report_ready) and report_evidence_link_count > 0");
        allocationRule.ApprovalState.Should().Be(ManualJournalEntryStatusDto.Approved.ToString());
        allocationRule.ApprovalReference.Should().Contain("approval-lp-1");
        allocationRule.ReplayTrace.Should().Contain("1 fund event(s)");
        allocationRule.Inputs.Should().ContainSingle(input =>
            input.Kind == "report-output" &&
            input.SourceId == reportOutput.ReportOutputId &&
            input.Amount == 125m &&
            input.Currency == "USD" &&
            input.EffectiveDate == new DateOnly(2026, 6, 30));
        allocationRule.RelatedFundEventIds.Should().ContainSingle().Which.Should().Be("fund-event:fund-alpha:capital-call");
        workbench.StatementLineage.Should().ContainSingle(item =>
            item.ReportOutputId == reportOutput.ReportOutputId &&
            item.HasRestatementLineage &&
            item.RestatementReasonCode == "capital-account-correction" &&
            item.RestatementApprover == "audit-partner" &&
            item.RestatementChangedLineCount == 1 &&
            item.RestatementEvidenceLinkCount == 1 &&
            item.RestatementEvidenceLinks.Contains("/evidence/report-pack/restatement") &&
            item.RestatementChangedLines.Count == 1 &&
            item.RestatementChangedLines[0].LineKey == "capital-account-ending" &&
            item.RestatementChangedLines[0].PreviousValue == "100.00" &&
            item.RestatementChangedLines[0].CurrentValue == "125.00" &&
            item.RestatementChangedLines[0].EvidenceLinks.Contains("/evidence/report-pack/restatement"));
        workbench.AuditDrillThroughs.Should().Contain(item =>
            item.Kind == "restatement" &&
            item.Route == reportOutput.EvidenceRoute &&
            item.EvidenceLinks.Contains("/evidence/report-pack/restatement"));
        workbench.LiveCapabilities.Should().Contain(item => item.Contains("restatement changed-line detail", StringComparison.OrdinalIgnoreCase));
        workbench.PlannedCapabilities.Should().Contain("Broad LP portal self-service");
    }

    [Fact]
    public async Task GetWorkbenchAsync_WhenFiltersDoNotMatchCapitalAccount_FailsClosedAndKeepsRowsEmpty()
    {
        var reportOutput = BuildPublishedReportOutput();
        var activity = BuildActivity(reportOutput);
        var service = new CapitalAccountWorkbenchService(new StubManualJournalEntryWorkbenchService(activity));

        var workbench = await service.GetWorkbenchAsync(
            "fund-alpha",
            capitalAccountId: "capital-account:fund-alpha:missing",
            investorId: "investor:missing",
            currency: "usd");

        workbench.StatusLabel.Should().Be("No capital accounts");
        workbench.StatusReason.Should().Contain("No investor-level capital accounts matched");
        workbench.CapitalAccountId.Should().Be("capital-account:fund-alpha:missing");
        workbench.InvestorId.Should().Be("investor:missing");
        workbench.Currency.Should().Be("USD");
        workbench.NetCapitalActivity.Should().BeNull();
        workbench.CurrencySummaries.Should().BeEmpty();
        workbench.InvestorAccountCount.Should().Be(0);
        workbench.FundEventCount.Should().Be(0);
        workbench.StatementCount.Should().Be(0);
        workbench.AuditDrillThroughCount.Should().Be(1);
        workbench.InvestorAccounts.Should().BeEmpty();
        workbench.AllocationRules.Should().BeEmpty();
        workbench.StatementLineage.Should().BeEmpty();
        workbench.WorkbenchRoute.Should().Contain("capitalAccountId=capital-account%3Afund-alpha%3Amissing");
        workbench.WorkbenchRoute.Should().Contain("investorId=investor%3Amissing");
        workbench.WorkbenchRoute.Should().Contain("currency=USD");
    }

    [Fact]
    public async Task GetWorkbenchAsync_WhenCancellationAlreadyRequested_ThrowsBeforeLoadingActivity()
    {
        var reportOutput = BuildPublishedReportOutput();
        var activity = BuildActivity(reportOutput);
        var service = new CapitalAccountWorkbenchService(new StubManualJournalEntryWorkbenchService(activity));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => service.GetWorkbenchAsync("fund-alpha", ct: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private static PrivateCapitalReportOutputDto BuildPublishedReportOutput()
        => new(
            "report-output:fund-alpha:lp-1:statement",
            "CapitalAccountStatement",
            "LP 1 Capital Account Statement",
            "/reporting/report-packs/lp-1",
            "fund-event:fund-alpha:capital-call",
            "CapitalCall",
            "capital-account:fund-alpha:lp-1",
            "investor:lp-1",
            ManualJournalEntryStatusDto.Approved,
            new DateOnly(2026, 6, 30),
            "USD",
            125m,
            1,
            ["/evidence/report-pack/published"],
            true,
            [],
            IsPublished: true,
            ReportPackId: "33333333-3333-3333-3333-333333333333",
            ReportWorkflowState: ReportPackWorkflowStateDto.Published.ToString(),
            PublicationManifestId: "manifest-from-output",
            RetainedManifestPath: "/evidence/report-packs/manifest-from-output.json",
            PublicationEvidenceHash: "hash-from-output",
            PublishedAtUtc: new DateTimeOffset(2026, 6, 30, 17, 0, 0, TimeSpan.Zero),
            PublishedBy: "publisher",
            ReportLineProvenanceCount: 1,
            ReportOutputRoute: "/api/ledger/private-capital/report-output?reportOutputId=report-output%3Afund-alpha%3Alp-1%3Astatement",
            EvidenceRoute: "/api/workstation/evidence/subjects/private-capital-fund-event/fund-event%3Afund-alpha%3Acapital-call/packet",
            CapitalAccountSubledgerRoute: "/api/ledger/private-capital/capital-account-subledger?capitalAccountId=capital-account%3Afund-alpha%3Alp-1");

    private static PrivateCapitalActivityProjectionDto BuildActivity(PrivateCapitalReportOutputDto reportOutput)
    {
        var fundEvent = new PrivateCapitalFundEventDto(
            "fund-event:fund-alpha:capital-call",
            "CapitalCall",
            ManualJournalEntryTypeDto.CapitalCall,
            ManualJournalEntryStatusDto.Approved,
            Guid.NewGuid(),
            new DateOnly(2026, 6, 30),
            "capital-account:fund-alpha:lp-1",
            "investor:lp-1",
            "USD",
            125m,
            125m,
            "Capital call",
            "payment:fund-alpha:lp-1",
            "settlement:fund-alpha:lp-1",
            ["/evidence/source"],
            [],
            DateTimeOffset.UtcNow,
            IsPosted: true,
            ApprovalId: "approval-lp-1");
        var subledgerEntry = new PrivateCapitalCapitalAccountSubledgerEntryDto(
            "subledger-entry:lp-1",
            fundEvent.CapitalAccountId,
            fundEvent.InvestorId,
            fundEvent.Currency,
            fundEvent.FundEventId,
            fundEvent.FundEventType,
            fundEvent.EntryType,
            ManualJournalEntryStatusDto.Approved,
            fundEvent.JournalEntryId,
            fundEvent.EffectiveDate,
            fundEvent.GrossAmount,
            fundEvent.NetCapitalActivity,
            fundEvent.NetCapitalActivity,
            fundEvent.Memo,
            ["/evidence/source"],
            [],
            DateTimeOffset.UtcNow,
            IsPosted: true);
        var ledgerImpact = new PrivateCapitalLedgerImpactDto(
            "ledger-impact:lp-1",
            fundEvent.JournalEntryId,
            fundEvent.FundEventId,
            fundEvent.FundEventType,
            fundEvent.CapitalAccountId,
            fundEvent.InvestorId,
            ManualJournalEntryStatusDto.Approved,
            fundEvent.EffectiveDate,
            fundEvent.Currency,
            125m,
            125m,
            0m,
            2,
            true,
            true,
            ["/evidence/source"],
            [new PrivateCapitalLedgerLineImpactDto("line-1", "Equity:Capital Contributions", AccountingTemplateLineSideDto.Credit, 125m, "USD", null, null, null, "/evidence/source")],
            []);
        var record = new PrivateCapitalFundEventLedgerRecordDto(
            "fund-event-record:lp-1",
            fundEvent.FundEventId,
            fundEvent.FundEventType,
            fundEvent.CapitalAccountId,
            fundEvent.InvestorId,
            ManualJournalEntryStatusDto.Approved,
            fundEvent.JournalEntryId,
            fundEvent.EffectiveDate,
            fundEvent.Currency,
            fundEvent.GrossAmount,
            fundEvent.NetCapitalActivity,
            0m,
            125m,
            fundEvent.Memo,
            fundEvent.PaymentIntentId,
            fundEvent.SettlementReference,
            "/api/ledger/private-capital/activity?fundEventId=fund-event%3Afund-alpha%3Acapital-call",
            "/api/workstation/evidence/subjects/private-capital-fund-event/fund-event%3Afund-alpha%3Acapital-call/packet",
            fundEvent.ApprovalId,
            "/accounting/approvals?approvalId=approval-lp-1",
            true,
            true,
            true,
            true,
            PrivateCapitalFundEventLedgerReadinessDto.Published,
            "Published",
            "Published report output retained.",
            "Open statement",
            reportOutput.ReportOutputRoute,
            1,
            1,
            1,
            1,
            0,
            reportOutput.ReportOutputId,
            reportOutput.ReportOutputType,
            reportOutput.ReportOutputRoute,
            reportOutput.ReportWorkflowState,
            reportOutput.PublicationManifestId,
            reportOutput.RetainedManifestPath,
            reportOutput.ReportLineProvenanceCount,
            ["/evidence/source"],
            fundEvent,
            [subledgerEntry],
            [ledgerImpact],
            [reportOutput],
            [],
            [new PrivateCapitalEvidenceCategoryDto("source-support", "Source support", true, "Source support retained.", 1, ["/evidence/source"], ["Source support"])]);
        var capitalAccount = new PrivateCapitalCapitalAccountActivityDto(
            fundEvent.CapitalAccountId,
            fundEvent.InvestorId,
            fundEvent.Currency,
            125m,
            0m,
            0m,
            0m,
            0m,
            125m,
            1,
            fundEvent.EffectiveDate,
            fundEvent.FundEventType,
            [fundEvent.FundEventId]);
        var subledger = new PrivateCapitalCapitalAccountSubledgerDto(
            "capital-account-subledger:lp-1",
            "fund-alpha",
            null,
            DateTimeOffset.UtcNow,
            fundEvent.CapitalAccountId,
            fundEvent.InvestorId,
            fundEvent.Currency,
            "/api/ledger/private-capital/capital-account-subledger?capitalAccountId=capital-account%3Afund-alpha%3Alp-1",
            125m,
            0m,
            0m,
            0m,
            0m,
            0m,
            125m,
            125m,
            1,
            0,
            1,
            1,
            1,
            0,
            fundEvent.EffectiveDate,
            fundEvent.EffectiveDate,
            fundEvent.FundEventType,
            ["/evidence/source"],
            capitalAccount,
            [record],
            [subledgerEntry],
            [ledgerImpact],
            [reportOutput],
            [],
            PrivateCapitalFundEventLedgerReadinessDto.Published,
            "Published",
            "Published statement retained.",
            "Open statement",
            reportOutput.ReportOutputRoute,
            [new PrivateCapitalEvidenceCategoryDto("report-output", "Report output", true, "Governed statement retained.", 1, ["/evidence/report-pack/published"], ["Governed report output"])]);

        return new PrivateCapitalActivityProjectionDto(
            "fund-alpha",
            null,
            DateTimeOffset.UtcNow,
            1,
            1,
            0,
            0,
            1,
            1,
            125m,
            "USD",
            [fundEvent],
            [capitalAccount],
            [subledgerEntry],
            [ledgerImpact],
            [reportOutput],
            [],
            [record],
            [subledger]);
    }

    private sealed class StubManualJournalEntryWorkbenchService : IManualJournalEntryWorkbenchService
    {
        private readonly PrivateCapitalActivityProjectionDto _activity;

        public StubManualJournalEntryWorkbenchService(PrivateCapitalActivityProjectionDto activity)
        {
            _activity = activity;
        }

        public Task<IReadOnlyList<string>> ListFundProfileIdsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>(["fund-alpha"]);

        public Task<ManualJournalEntryWorkbenchDto> GetWorkbenchAsync(string? fundProfileId = null, Guid? ledgerBookId = null, CancellationToken ct = default, string? tenantId = null, string? companyId = null)
            => Task.FromResult(new ManualJournalEntryWorkbenchDto("fund-alpha", ledgerBookId, DateTimeOffset.UtcNow, [], [], [], [], _activity));

        public (string? TenantId, string? CompanyId) RequestedScope { get; private set; }

        public Task<PrivateCapitalActivityProjectionDto> GetPrivateCapitalActivityAsync(string? fundProfileId = null, Guid? ledgerBookId = null, CancellationToken ct = default, string? tenantId = null, string? companyId = null)
        {
            RequestedScope = (tenantId, companyId);
            return Task.FromResult(_activity);
        }

        public Task<ManualJournalEntryDraftDto> SaveDraftAsync(SaveManualJournalEntryDraftRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<ManualJournalEntryDraftDto> ValidateDraftAsync(ValidateManualJournalEntryDraftRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<ManualJournalEntryDraftDto> SubmitApprovalAsync(SubmitManualJournalEntryApprovalRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();
    }
}
