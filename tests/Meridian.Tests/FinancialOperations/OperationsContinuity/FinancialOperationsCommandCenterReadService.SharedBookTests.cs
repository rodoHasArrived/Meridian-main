using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Ui.Shared.Services;
using NSubstitute;

namespace Meridian.Tests.FinancialOperations.OperationsContinuity;

public sealed partial class FinancialOperationsCommandCenterReadServiceTests
{
    [Theory]
    [InlineData(FundStructureNodeKindDto.Entity)]
    [InlineData(FundStructureNodeKindDto.Fund)]
    [InlineData(FundStructureNodeKindDto.Sleeve)]
    [InlineData(FundStructureNodeKindDto.Vehicle)]
    public async Task SharedBook_CloseBindsAllAccountsAndRechecksThemAtLock(FundStructureNodeKindDto kind)
    {
        static OperationsReportPackReadinessDto Report(string package, string revision) => new(true, package, null,
            [new($"accounting-report-package-revision:{revision}", "Reviewed journal revision",
                null, "accounting-report-package-revision", DateTimeOffset.UtcNow)]);
        var workflow = CreateWorkflow() with { ReportPackReadiness = Report("member-a", "current") };
        var books = CreateBookService();
        var period = (await books.ListPeriodsAsync(new LedgerPeriodQuery(LedgerBookId: BookId))).Single();
        var first = new AccountSummaryDto(workflow.FundAccountId, default, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), "A", "Primary", "USD", "Custodian", true, DateTimeOffset.UnixEpoch,
            null, null, null, null, null);
        var second = first with
        {
            AccountId = Guid.NewGuid(),
            AccountCode = "B",
            EntityId = kind == FundStructureNodeKindDto.Entity ? first.EntityId : Guid.NewGuid()
        };
        var owner = kind switch
        {
            FundStructureNodeKindDto.Entity => first.EntityId,
            FundStructureNodeKindDto.Fund => first.FundId,
            FundStructureNodeKindDto.Sleeve => first.SleeveId,
            _ => first.VehicleId
        };
        var now = DateTimeOffset.UtcNow;
        var book = new LedgerBookDto(BookId, "fund-alpha", owner!.Value, kind, "Shared", "USD", now, now);
        books.GetBookAsync(BookId, Arg.Any<CancellationToken>()).Returns(book);
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(first.AccountId, Arg.Any<CancellationToken>()).Returns(first);
        var roster = new[] { second, first };
        accounts.ListAccountsAsync(null, null, null, Arg.Any<CancellationToken>()).Returns(_ => roster);

        var covered = new[] { first, second };
        var coverage = Substitute.For<ISourceCoverageReader>();
        coverage.ReadAsync(Arg.Any<CloseReadinessScopeDto>(), "tenant", "company", Arg.Any<CancellationToken>())
            .Returns(info =>
            {
                var scope = info.ArgAt<CloseReadinessScopeDto>(0);
                if (scope.PeriodId != period.PeriodId.ToString("D"))
                    return null;
                var window = new CoveragePeriod("tenant", "company", new("fund-alpha", BookId, period.PeriodId, period.EndDate), period.StartDate);
                return SourceCoverage.Snapshot(window, first.AccountId, covered.Select(member =>
                {
                    var expected = new CoverageExpectation(window, new(member.AccountId, "bank", member.AccountCode,
                        "Cash", period.EndDate, period.EndDate, now.AddDays(1)), "controller", now);
                    var missing = SourceCoverage.Evaluate(expected, [], true, now, []);
                    var accepted = missing.Exceptions.Select(e => new CoverageDisposition(e.Id, "reviewer", "Manual evidence", now));
                    return SourceCoverage.Evaluate(expected, [], true, now, accepted.ToArray());
                }));
            });
        var classification = new MemberControl("classification");
        var batches = new MemberControl("import-completeness");
        var journals = new MemberControl("journal-population", true);
        var entity = first.EntityId!.Value.ToString("D");
        var sibling = workflow with
        {
            WorkflowId = Guid.NewGuid(),
            FundAccountId = second.AccountId,
            PeriodId = period.PeriodId.ToString("D"),
            ReportPackReadiness = Report("member-b", "reviewed")
        };
        var reports = Substitute.For<IOperationsReportPackAuthority>();
        var selectedReport = workflow.ReportPackReadiness;
        var siblingReport = sibling.ReportPackReadiness;
        reports.ResolveAsync(workflow, "member-a", "tenant", "company", Arg.Any<CancellationToken>()).Returns(_ => selectedReport);
        reports.ResolveAsync(sibling, "member-b", "tenant", "company", Arg.Any<CancellationToken>()).Returns(_ => siblingReport);
        var selectedSummary = (await new StubOperationsContinuityWorkflowService(workflow).ListAsync()).Single();
        var siblingSummary = (await new StubOperationsContinuityWorkflowService(sibling).ListAsync()).Single();
        var summaries = new[] { selectedSummary };
        var workflows = Substitute.For<IOperationsContinuityWorkflowService>();
        workflows.ListAsync(Arg.Any<Guid?>(), Arg.Any<string?>(), null, Arg.Any<CancellationToken>(), BookId)
            .Returns(call => summaries.Where(w => (!call.ArgAt<Guid?>(0).HasValue || w.FundAccountId == call.ArgAt<Guid?>(0))
                && (call.ArgAt<string?>(1) == null || w.PeriodId == call.ArgAt<string?>(1))).ToArray());
        workflows.GetAsync(workflow.WorkflowId, Arg.Any<CancellationToken>()).Returns(workflow);
        workflows.GetAsync(sibling.WorkflowId, Arg.Any<CancellationToken>()).Returns(sibling);
        var calendar = Substitute.For<IOperationsCloseCalendarService>();
        calendar.GetCalendarAsync(first.AccountId, workflow.PeriodId, Arg.Any<CancellationToken>()).Returns(ReadyCalendar(workflow));
        var siblingCalendar = ReadyCalendar(sibling);
        calendar.GetCalendarAsync(second.AccountId, sibling.PeriodId, Arg.Any<CancellationToken>()).Returns(_ => siblingCalendar);
        var plans = CreateClosePlanService(workflow);
        var siblingPlan = (await CreateClosePlanService(sibling).GetPeriodPlanScopedAsync(sibling.WorkflowId, "tenant", "company"))!;
        plans.GetPeriodPlanScopedAsync(sibling.WorkflowId, "tenant", "company", Arg.Any<CancellationToken>()).Returns(_ => siblingPlan);
        var cockpit = Substitute.For<IPrivateCapitalCloseCockpitService>();
        cockpit.GetCockpitAsync("fund-alpha", BookId, first.AccountId, workflow.PeriodId, entity,
            Arg.Any<CancellationToken>(), "tenant", "company").Returns(FreshCockpit(workflow) with { EntityId = entity });
        cockpit.GetCockpitAsync("fund-alpha", BookId, second.AccountId, sibling.PeriodId, second.EntityId.ToString(),
            Arg.Any<CancellationToken>(), "tenant", "company").Returns(FreshCockpit(sibling) with { EntityId = second.EntityId.ToString() });
        var service = new FinancialOperationsCommandCenterReadService(workflows, calendar, cockpit,
            books, plans, new CloseReadinessSubjectSource(books, accounts, () => reports),
            coverage: coverage, financialChecks: [classification, batches, journals]);
        async Task<CloseReadinessProjectionDto> Read() => (await service.GetCommandCenterAsync("fund-alpha", BookId,
            first.AccountId, workflow.PeriodId, entity, tenantId: "tenant", companyId: "company")).CloseReadiness!;

        var decision = await Read();
        decision.Blockers.Should().BeEmpty();
        decision.IsReadyToClose.Should().BeTrue();
        decision.Scope.PeriodId.Should().Be(workflow.PeriodId);
        journals.Seen.Should().HaveCount(2);
        classification.Seen.Should().HaveCount(4).And.OnlyContain(s => s.PeriodId == period.PeriodId.ToString("D"));
        batches.Seen.Should().Contain(s => s.FundAccountId == second.AccountId && s.EntityId == second.EntityId.ToString());
        Task<bool> Verify() => service.MatchesFinancialEvidenceAsync(decision.Scope, decision.FinancialEvidenceVersion!,
            "tenant", "company", default);
        roster = [first, second];
        (await Verify()).Should().BeTrue();
        classification.Block = second.AccountId;
        (await Verify()).Should().BeFalse();
        (await Read()).Blockers.Should().Contain(b => b.ContributorId == "classification");
        classification.Block = null;
        batches.Block = second.AccountId;
        (await Read()).Blockers.Should().Contain(b => b.ContributorId == "import-completeness");
        batches.Block = null;
        covered = [first];
        (await Read()).Blockers.Should().Contain(b => b.ContributorId == "book-membership");
        (await Verify()).Should().BeFalse();
        roster = [first];
        (await Verify()).Should().BeFalse();
        roster = [first, second with { IsActive = false }];
        (await Read()).IsReadyToClose.Should().BeFalse();
        roster = covered = [first, second];
        (await Verify()).Should().BeTrue();

        // A second real workflow is subject to all close gates, even if it uses the canonical ID.
        summaries = [selectedSummary, siblingSummary];
        (await Verify()).Should().BeFalse("a new member workflow needs a refreshed review");
        decision = await Read();
        decision.Blockers.Should().BeEmpty();
        (await Verify()).Should().BeTrue();
        // A re-reviewed after a backdated journal. B's stored readiness and workflow
        // version are unchanged, but the report authority no longer supports its approval.
        siblingReport = new(false, null, "A journal posted after certification.", []);
        (await Verify()).Should().BeFalse();
        (await Read()).Blockers.Should().Contain(b => b.ContributorId == "book-membership"
            && b.Message.Contains(second.AccountId.ToString("D")));
        siblingReport = Report("member-b", "after-adjustment");
        (await Verify()).Should().BeFalse("a rebuilt report still needs review");
        (await Read()).IsReadyToClose.Should().BeFalse();
        siblingReport = sibling.ReportPackReadiness;
        (await Verify()).Should().BeTrue();
        selectedReport = Report("member-a", "changed-at-lock");
        (await Verify()).Should().BeFalse();
        selectedReport = workflow.ReportPackReadiness;
        (await Verify()).Should().BeTrue();
        siblingCalendar = siblingCalendar with { Items = [siblingCalendar.Items.Single() with { OpenChecklistCount = 1 }] };
        (await Read()).Blockers.Should().Contain(b => b.ContributorId == "book-membership");
        (await Verify()).Should().BeFalse();
        siblingCalendar = ReadyCalendar(sibling);
        siblingPlan = siblingPlan with { EvidenceVersion = "updated-signoffs" };
        (await Verify()).Should().BeFalse("the reviewed membership includes each member's sign-off evidence");
        decision = await Read();
        (await Verify()).Should().BeTrue();
        summaries = [selectedSummary, siblingSummary with { Version = siblingSummary.Version + 1 }];
        (await Read()).IsReadyToClose.Should().BeFalse();
        summaries = [selectedSummary, siblingSummary, siblingSummary with { WorkflowId = Guid.NewGuid(), PeriodId = workflow.PeriodId }];
        (await Read()).IsReadyToClose.Should().BeFalse();
        summaries = [selectedSummary, siblingSummary];
        books.ListPeriodsAsync(Arg.Any<LedgerPeriodQuery>(), Arg.Any<CancellationToken>())
            .Returns(new[] { period, period with { PeriodId = Guid.NewGuid() } });
        (await Read()).IsReadyToClose.Should().BeFalse();
        (await Verify()).Should().BeFalse();
    }

    private sealed class MemberControl(string id, bool book = false) : IFinancialCloseContributor
    {
        public string ContributorId => id;
        public string Owner => "Accounting";
        public bool AppliesToWholeBook => book;
        public Guid? Block { get; set; }
        public List<CloseReadinessScopeDto> Seen { get; } = [];

        public Task<FinancialCloseCheckDto?> EvaluateAsync(CloseReadinessScopeDto scope, string? tenantId,
            string? companyId, CancellationToken ct)
        {
            Seen.Add(scope);
            return Task.FromResult<FinancialCloseCheckDto?>(new(scope.FundAccountId == Block ? "Blocked" : "Ready",
                DateTimeOffset.UtcNow, [$"{id}:current"]));
        }
    }
}
