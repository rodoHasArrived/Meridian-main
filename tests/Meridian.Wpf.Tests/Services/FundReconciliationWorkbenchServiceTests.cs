#if WINDOWS
using System.IO;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Contracts.Reconciliation;
using Meridian.Wpf.Models;
using Meridian.Wpf.Services;
using Meridian.Wpf.Tests.Support;

namespace Meridian.Wpf.Tests.Services;

public sealed class FundReconciliationWorkbenchServiceTests
{
    [Theory]
    [InlineData("alpha-fund", "statement-run", true)]
    [InlineData("other-fund", "run-fund-ops", false)]
    [InlineData(null, "run-fund-ops", true)]
    [InlineData(null, "statement-run", false)]
    public async Task Explicit_fund_scope_controls_statement_queue_membership(string? fund, string runId, bool included)
    {
        var start = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        var lineage = new ReconciliationBreakLineageDto("line", "scope", "occ", 1, "Cleared", start, start,
            start.AddDays(1), "last", start.AddDays(2), "clearing");
        var item = new ReconciliationBreakQueueItem("statement-break", runId, "Statement",
            ReconciliationBreakCategory.CashMismatch, ReconciliationBreakQueueStatus.InReview, 10m,
            "Cash variance", null, start, start) { FundProfileId = fund, Lineage = lineage };
        var context = await CreateContextAsync(new FakeWorkstationReconciliationApiClient([item]));
        var snapshot = await context.Service.GetSnapshotAsync("alpha-fund");
        snapshot.BreakQueueItems.Should().HaveCount(included ? 1 : 0);
        if (included)
        {
            var row = snapshot.BreakQueueItems.Single();
            row.Lineage.Should().Be(lineage);
            row.SourceObservationLabel.Should().Be("Source cleared");
            row.ObservedOccurrenceAge.Should().Contain("48");
            row.Status.Should().Be(ReconciliationBreakQueueStatus.InReview);
            row.SourceObservationDetail.Should().Contain("does not resolve governed casework");
        }
    }

    [Fact]
    public async Task GetSnapshotAsync_SortsBreakQueue_AndBuildsRunRowsFromServerApiOnly()
    {
        var context = await CreateContextAsync();

        var snapshot = await context.Service.GetSnapshotAsync("alpha-fund");

        snapshot.BreakQueueItems.Should().HaveCount(3);
        snapshot.BreakQueueItems.Select(item => item.BreakId).Should().ContainInOrder(
            "run-fund-ops:open-large",
            "run-fund-ops:open-small",
            "run-fund-ops:reviewed-gap");
        snapshot.RunRows.Should().Contain(row => row.SourceType == FundReconciliationSourceType.StrategyRun);
        // The desktop-local fund-account JSON universe recorded in CreateContextAsync must
        // not surface beside the server break queue: one screen, one source of truth.
        snapshot.RunRows.Should().NotContain(row => row.SourceType == FundReconciliationSourceType.AccountRun);
        snapshot.RunRows.First().HasOpenExceptions.Should().BeTrue();
        snapshot.ReadAvailability.Should().Be(FundReconciliationReadAvailability.Available);
        snapshot.KnownRunCount.Should().Be(1);
        snapshot.MissingRunCount.Should().Be(0);
        snapshot.UnavailableRunCount.Should().Be(0);
        snapshot.BreakQueueReadAvailable.Should().BeTrue();
        snapshot.CalibrationReadAvailable.Should().BeTrue();
        snapshot.InReviewBreakCount.Should().Be(1);
        snapshot.CalibrationSummary.Should().NotBeNull();
        snapshot.CalibrationSummary!.Status.Should().Be(ReconciliationCalibrationStatusDto.ReviewRequired);
        snapshot.CalibrationProfiles.Should().ContainSingle(profile =>
            profile.ToleranceProfileId == "price-variance-ops" &&
            profile.ExceptionRoute == "fund-ops-review" &&
            profile.PendingSignoffCount == 2);
        snapshot.BreakQueueItems[0].ExplanationSummary.Should().Be("Broker statement amount mismatch requires controller review.");
        snapshot.BreakQueueItems[0].SourceSystemsLabel.Should().Be("broker, Meridian ledger");
        snapshot.BreakQueueItems[0].ProbableCauseLabel.Should().Contain("provider market value");
        snapshot.BreakQueueItems[0].LedgerImpactLabel.Should().Contain("Securities value");
        snapshot.BreakQueueItems[0].SuggestedNextActionLabel.Should().Contain("Attach broker statement");
        snapshot.BreakQueueItems[0].EvidenceLinksLabel.Should().Contain("statement-hash:open-large");
    }

    [Fact]
    public async Task GetSnapshotAsync_WhenRunDetailApiUnavailable_ReportsUnavailableWithoutLocalFallback()
    {
        var context = await CreateContextAsync(new UnavailableWorkstationReconciliationApiClient());

        var snapshot = await context.Service.GetSnapshotAsync("alpha-fund");

        snapshot.BreakQueueItems.Should().BeEmpty();
        snapshot.CalibrationProfiles.Should().BeEmpty();
        snapshot.CalibrationSummary.Should().BeNull(
            "an empty fallback after an API failure is not evidence that calibration is Ready");
        // An API outage remains explicitly unavailable; it must never be papered over with the
        // desktop-local fund-account universe, an in-process recomputation, or a verified-zero queue.
        snapshot.RunRows.Should().BeEmpty();
        snapshot.Summary.RunCount.Should().Be(0);
        snapshot.Summary.OpenBreakCount.Should().Be(0);
        snapshot.ReadAvailability.Should().Be(FundReconciliationReadAvailability.Unavailable);
        snapshot.KnownRunCount.Should().Be(1);
        snapshot.MissingRunCount.Should().Be(0);
        snapshot.UnavailableRunCount.Should().Be(1);
        snapshot.Summary.ComparableBreakAmountTotal.Should().BeNull();
        snapshot.Summary.BreakAmountUnavailableReason.Should().NotBeNullOrWhiteSpace();
        snapshot.BreakQueueReadAvailable.Should().BeFalse();
        snapshot.CalibrationReadAvailable.Should().BeFalse();
        snapshot.InReviewBreakCount.Should().Be(0);
        snapshot.CaseTaxonomy.Should().BeNull("resolve codes are not invented when the server is unreachable");
    }

    // reconciliation-001: the desktop sends the case version the operator reviewed, so the server runs
    // its guarded casework checks; resolve carries the governed codes and evidence, dismiss carries
    // neither and needs no independent approval.
    [Fact]
    public async Task ResolveAndDismiss_SendTheReviewedVersion_AndOnlyResolveCarriesTheGovernedDecision()
    {
        var start = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        ReconciliationBreakQueueItem Break(string breakId, long version)
            => new(breakId, "run-fund-ops", "Statement", ReconciliationBreakCategory.CashMismatch,
                ReconciliationBreakQueueStatus.InReview, 10m, "Cash variance", "ops-1", start, start, Version: version)
            { FundProfileId = "alpha-fund" };
        var apiClient = new FakeWorkstationReconciliationApiClient([Break("break-resolve", 7), Break("break-dismiss", 4)]);
        var context = await CreateContextAsync(apiClient);

        var snapshot = await context.Service.GetSnapshotAsync("alpha-fund");
        snapshot.CaseTaxonomy.Should().BeSameAs(FakeWorkstationReconciliationApiClient.DefaultCaseTaxonomy);
        var toResolve = snapshot.BreakQueueItems.Single(row => row.BreakId == "break-resolve");
        var toDismiss = snapshot.BreakQueueItems.Single(row => row.BreakId == "break-dismiss");
        toResolve.Version.Should().Be(7);
        toDismiss.Version.Should().Be(4);

        (await context.Service.ResolveAsync(toResolve, "ops-1", "Bank fee booked.",
            new FundReconciliationResolutionDecision("BrokerCashTiming", "LedgerAdjusted", " journal:JE-1042 "))).Success.Should().BeTrue();
        (await context.Service.DismissAsync(toDismiss, "ops-1", "Duplicate statement line.")).Success.Should().BeTrue();

        apiClient.ResolveRequests.Should().HaveCount(2);
        var resolve = apiClient.ResolveRequests[0];
        resolve.Status.Should().Be(ReconciliationBreakQueueStatus.Resolved);
        resolve.ExpectedVersion.Should().Be(7);
        resolve.RootCauseCode.Should().Be("BrokerCashTiming");
        resolve.ResolutionCode.Should().Be("LedgerAdjusted");
        resolve.ResolutionNote.Should().Be("Bank fee booked. Evidence: journal:JE-1042");
        resolve.OperatorRationale.Should().Be("Bank fee booked.");

        var dismiss = apiClient.ResolveRequests[1];
        dismiss.Status.Should().Be(ReconciliationBreakQueueStatus.Dismissed);
        dismiss.ExpectedVersion.Should().Be(4);
        dismiss.RootCauseCode.Should().BeNull("the server records DismissedFalsePositive for a dismissal");
        dismiss.ResolutionCode.Should().BeNull();
    }

    [Fact]
    public async Task Casework_actions_post_to_their_governed_route_with_the_reviewed_version_and_human_origin()
    {
        var start = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        var item = new ReconciliationBreakQueueItem("break-waive", "run-fund-ops", "Statement",
            ReconciliationBreakCategory.CashMismatch, ReconciliationBreakQueueStatus.InReview, 10m,
            "Cash variance", "ops-1", start, start, Version: 5)
        {
            FundProfileId = "alpha-fund",
            LifecycleState = ReconciliationCaseLifecycleState.Investigating
        };
        var apiClient = new FakeWorkstationReconciliationApiClient([item]);
        var context = await CreateContextAsync(apiClient);
        var row = (await context.Service.GetSnapshotAsync("alpha-fund")).BreakQueueItems.Single();
        row.LifecycleState.Should().Be(ReconciliationCaseLifecycleState.Investigating);

        var result = await context.Service.ApplyCaseworkAsync(row, new FundReconciliationCaseworkRequest(
            FundReconciliationCaseworkAction.Waive,
            " ops-1 ",
            Reason: " Below materiality. ",
            EvidenceReference: " evidence:memo-7 ",
            ApprovalActor: " controller-2 ",
            ApprovalReference: " APPROVAL-9 "));

        result.Success.Should().BeTrue();
        var (route, command) = apiClient.CaseworkRequests.Single();
        route.Should().Be(Meridian.Contracts.Api.UiApiRoutes.ReconciliationBreakWaive);
        command.Action.Should().Be(ReconciliationCaseworkAction.Waive);
        command.ExpectedVersion.Should().Be(5);
        command.ActionOrigin.Should().Be(OperationsActionOriginDto.HumanOperator);
        command.Actor.Should().Be("ops-1");
        command.Reason.Should().Be("Below materiality.");
        command.EvidenceLinks.Should().Equal("evidence:memo-7");
        command.ApprovalActor.Should().Be("controller-2");
        command.ApprovalReference.Should().Be("APPROVAL-9");
        command.CommandId.Should().NotBeNullOrWhiteSpace();
        command.Source.Should().Be("wpf-workstation");
    }

    [Theory]
    [InlineData(FundReconciliationCaseworkAction.Assign, ReconciliationCaseworkAction.Assign, "/assign")]
    [InlineData(FundReconciliationCaseworkAction.Supersede, ReconciliationCaseworkAction.Supersede, "/supersede")]
    [InlineData(FundReconciliationCaseworkAction.SignOff, ReconciliationCaseworkAction.SignOff, "/sign-off")]
    [InlineData(FundReconciliationCaseworkAction.Reopen, ReconciliationCaseworkAction.Reopen, "/reopen")]
    public void Casework_command_maps_each_action_to_its_route(
        FundReconciliationCaseworkAction action, ReconciliationCaseworkAction expected, string routeSuffix)
    {
        var row = new FundReconciliationBreakQueueRow("break-1", "run-1", "Strategy", "Break 1",
            ReconciliationBreakQueueStatus.Open, "Open", "", "Cash", 1m, "1.00", "reason", "ops-1",
            DateTimeOffset.UnixEpoch, "", DateTimeOffset.UnixEpoch, "") { Version = 3 };

        var (route, command) = FundReconciliationWorkbenchService.BuildCaseworkCommand(row,
            new FundReconciliationCaseworkRequest(action, "ops-1", Reason: "   ", Assignee: "ops-2",
                SupersedingBreakId: "break-2", Privileged: true));

        route.Should().EndWith(routeSuffix);
        command.Action.Should().Be(expected);
        command.ExpectedVersion.Should().Be(3);
        command.Reason.Should().BeNull("a blank reason is not sent as a reason");
        command.EvidenceLinks.Should().BeNull();
        command.Assignee.Should().Be("ops-2");
        command.SupersedingBreakId.Should().Be("break-2");
        command.Privileged.Should().BeTrue();
    }

    [Fact]
    public async Task Audit_history_is_listed_newest_first_with_lifecycle_moves_and_actor()
    {
        var start = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        var item = new ReconciliationBreakQueueItem("break-audit", "run-fund-ops", "Statement",
            ReconciliationBreakCategory.CashMismatch, ReconciliationBreakQueueStatus.Resolved, 10m,
            "Cash variance", "ops-1", start, start) { FundProfileId = "alpha-fund" };
        var apiClient = new FakeWorkstationReconciliationApiClient([item]);
        apiClient.AuditHistory["break-audit"] =
        [
            new ReconciliationBreakQueueAuditEvent("e1", "break-audit", "Detected", null, ReconciliationBreakQueueStatus.Open,
                null, ReconciliationCaseLifecycleState.Open, start, null, null, null, null),
            new ReconciliationBreakQueueAuditEvent("e2", "break-audit", "Waived", ReconciliationBreakQueueStatus.Open,
                ReconciliationBreakQueueStatus.Resolved, ReconciliationCaseLifecycleState.Open, ReconciliationCaseLifecycleState.Resolved,
                start.AddHours(2), null, null, "ops-1", " Below materiality. ", Actor: "ops-1")
        ];
        var context = await CreateContextAsync(apiClient);
        var row = (await context.Service.GetSnapshotAsync("alpha-fund")).BreakQueueItems.Single();

        var rows = await context.Service.GetAuditHistoryAsync(row);

        rows.Should().HaveCount(2);
        rows[0].LifecycleText.Should().Be("Open -> Resolved");
        rows[0].ActorText.Should().Be("ops-1");
        rows[0].NoteText.Should().Be("Below materiality.");
        rows[1].LifecycleText.Should().Be("Open");
        rows[1].ActorText.Should().Be("system");

        var missing = await context.Service.GetAuditHistoryAsync(row with { BreakId = "break-unknown" });
        missing.Should().BeEmpty();
    }

    [Fact]
    public async Task Dismiss_FromAStaleView_IsRefusedAsAVersionConflict()
    {
        var start = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        var item = new ReconciliationBreakQueueItem("break-stale", "run-fund-ops", "Statement",
            ReconciliationBreakCategory.CashMismatch, ReconciliationBreakQueueStatus.InReview, 10m,
            "Cash variance", "ops-1", start, start, Version: 3) { FundProfileId = "alpha-fund" };
        var apiClient = new FakeWorkstationReconciliationApiClient([item]);
        var context = await CreateContextAsync(apiClient);
        var row = (await context.Service.GetSnapshotAsync("alpha-fund")).BreakQueueItems.Single();
        var staleRow = row with { Version = 2 };

        var result = await context.Service.DismissAsync(staleRow, "ops-1", "Duplicate statement line.");

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("version conflict");
    }

    [Fact]
    public async Task GetSnapshotAsync_WhenRunDetailIsMissing_PreservesVerifiedMissingState()
    {
        var context = await CreateContextAsync(new FakeWorkstationReconciliationApiClient());

        var snapshot = await context.Service.GetSnapshotAsync("alpha-fund");

        snapshot.RunRows.Should().BeEmpty();
        snapshot.Summary.RunCount.Should().Be(0);
        snapshot.ReadAvailability.Should().Be(FundReconciliationReadAvailability.Available);
        snapshot.KnownRunCount.Should().Be(1);
        snapshot.MissingRunCount.Should().Be(1);
        snapshot.UnavailableRunCount.Should().Be(0);
    }

    [Fact]
    public async Task GetSnapshotAsync_WhenOneRunDetailThrows_ReportsDegradedState()
    {
        var apiClient = new FakeWorkstationReconciliationApiClient(
            runDetails: [BuildStrategyDetail("run-fund-ops")]);
        apiClient.UnavailableRunIds.Add("run-partial-outage");
        var context = await CreateContextAsync(apiClient, includeSecondRun: true);

        var snapshot = await context.Service.GetSnapshotAsync("alpha-fund");

        snapshot.RunRows.Should().ContainSingle(row => row.RunId == "run-fund-ops");
        snapshot.Summary.RunCount.Should().Be(1);
        snapshot.ReadAvailability.Should().Be(FundReconciliationReadAvailability.Degraded);
        snapshot.KnownRunCount.Should().Be(2);
        snapshot.MissingRunCount.Should().Be(0);
        snapshot.UnavailableRunCount.Should().Be(1);
        snapshot.Summary.ComparableBreakAmountTotal.Should().BeNull();
        snapshot.Summary.BreakAmountUnavailableReason.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task GetSnapshotAsync_WhenCallerCancels_DoesNotConvertCancellationToUnavailableState()
    {
        using var cancellation = new CancellationTokenSource();
        var apiClient = new FakeWorkstationReconciliationApiClient(
            runDetails: [BuildStrategyDetail("run-fund-ops")])
        {
            LatestRunDetailReadStarted = cancellation.Cancel
        };
        var context = await CreateContextAsync(apiClient);

        Func<Task> act = () => context.Service.GetSnapshotAsync("alpha-fund", cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task GetBreakDetailAsync_HighlightsFocusedBreak_AndIncludesSecurityCoverage()
    {
        var context = await CreateContextAsync();
        var snapshot = await context.Service.GetSnapshotAsync("alpha-fund");
        var breakRow = snapshot.BreakQueueItems.First(item => item.BreakId == "run-fund-ops:open-large");

        var detail = await context.Service.GetBreakDetailAsync(breakRow, "USD");

        detail.Should().NotBeNull();
        detail!.SourceType.Should().Be(FundReconciliationSourceType.StrategyRun);
        detail.SupportsBreakActions.Should().BeTrue();
        detail.ExceptionRows.Should().ContainSingle(row => row.IsHighlighted && row.RowKey == "open-large");
        detail.SecurityCoverageRows.Should().ContainSingle(row => row.Symbol == "TSLA");
        detail.AuditRows.Should().NotBeEmpty();
    }

    [Fact]
    public async Task GetRunDetailAsync_ForStrategyRun_ReturnsServerBackedReadOnlyDetail()
    {
        var context = await CreateContextAsync();
        var snapshot = await context.Service.GetSnapshotAsync("alpha-fund");
        var strategyRun = snapshot.RunRows.Single(row => row.SourceType == FundReconciliationSourceType.StrategyRun);

        var detail = await context.Service.GetRunDetailAsync(strategyRun, "USD");

        detail.Should().NotBeNull();
        detail!.SourceType.Should().Be(FundReconciliationSourceType.StrategyRun);
        detail.SupportsBreakActions.Should().BeFalse();
        detail.RunId.Should().Be("run-fund-ops");
        detail.AllCheckRows.Should().NotBeEmpty();
        detail.ExceptionRows.Should().NotBeEmpty();
        detail.AuditRows.Should().HaveCountGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task GetRunDetailAsync_ForAccountRunSupersededByCorrectedEvidence_ShowsResolvedHistoryNotOpenExceptions()
    {
        var context = await CreateContextAsync();
        var asOf = new DateOnly(2026, 3, 21);
        // A wrong internal balance opens a cash break; the corrected balance resolves it in a later run.
        await context.FundAccountService.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
            context.AccountId, asOf, "USD", 700m, "test", "test", SecuritiesMarketValue: 250m));
        var broken = await context.FundAccountService.ReconcileAccountAsync(new ReconcileAccountRequest(context.AccountId, asOf, "test"));
        // The operator opened the account run while it was the latest; the detail is read live when
        // opened. Snapshot run rows are strategy runs only, so the account row is built as the
        // account ledger lists it.
        var runRow = new FundReconciliationRunRow(
            RowKey: $"account:{broken.ReconciliationRunId:N}",
            ReconciliationRunId: broken.ReconciliationRunId,
            AccountId: context.AccountId,
            SourceType: FundReconciliationSourceType.AccountRun,
            ScopeLabel: "Account",
            ScopeIcon: "\u25A3",
            PrimaryLabel: "Operating account",
            SecondaryLabel: context.AccountId.ToString("N"),
            Status: "Break",
            StatusLabel: "Break",
            StatusIcon: "\u26A0",
            AsOfDate: asOf,
            AsOfDateText: asOf.ToString("yyyy-MM-dd"),
            TotalChecks: 1,
            TotalMatched: 0,
            TotalBreaks: 1,
            BreakAmountTotal: 50m,
            BreakAmountText: "$50.00",
            RequestedAt: DateTimeOffset.UtcNow,
            RequestedAtText: "now",
            CompletedAt: DateTimeOffset.UtcNow,
            CompletedAtText: "now",
            SecurityIssueCount: 0,
            HasSecurityCoverageIssues: false,
            CoverageLabel: "Security Master aligned");
        await context.FundAccountService.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
            context.AccountId, asOf, "USD", 750m, "test", "test", SecuritiesMarketValue: 250m));
        await context.FundAccountService.ReconcileAccountAsync(new ReconcileAccountRequest(context.AccountId, asOf, "test"));
        var results = await context.FundAccountService.GetReconciliationResultsAsync(broken.ReconciliationRunId);
        var resolved = results.Should().ContainSingle(result => !result.IsMatch && result.ResolvedAt != null).Subject;

        var detail = await context.Service.GetRunDetailAsync(runRow, "USD");

        detail.Should().NotBeNull();
        detail!.ExceptionRows.Should().NotContain(row => row.RowKey == resolved.ResultId.ToString("N"),
            "a result resolved by a later reconciliation is history, not an open exception");
        var history = detail.AllCheckRows.Single(row => row.RowKey == resolved.ResultId.ToString("N"));
        history.StatusLabel.Should().Be("Resolved");
        history.StatusIcon.Should().Be("\u2713");
    }

    private static async Task<WorkbenchContext> CreateContextAsync(
        IWorkstationReconciliationApiClient? apiClientOverride = null,
        bool includeSecondRun = false)
    {
        var storagePath = Path.Combine(
            Path.GetTempPath(),
            "meridian-workbench-service-tests",
            $"{Guid.NewGuid():N}.json");

        var fundContext = new FundContextService(storagePath);
        await fundContext.UpsertProfileAsync(new FundProfileDetail(
            FundProfileId: "alpha-fund",
            DisplayName: "Alpha Fund",
            LegalEntityName: "Alpha Fund LP",
            BaseCurrency: "USD",
            DefaultWorkspaceId: "governance",
            DefaultLandingPageTag: "FundLedger",
            DefaultLedgerScope: FundLedgerScope.Consolidated,
            EntityIds: ["entity-alpha"],
            SleeveIds: ["sleeve-credit"],
            VehicleIds: ["vehicle-master"],
            IsDefault: true));
        await fundContext.SelectFundProfileAsync("alpha-fund");

        var lookup = new StubSecurityReferenceLookup();
        lookup.Register("AAPL", new WorkstationSecurityReference(
            SecurityId: Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            DisplayName: "Apple Inc.",
            AssetClass: "Equity",
            Currency: "USD",
            Status: SecurityStatusDto.Active,
            PrimaryIdentifier: "AAPL"));

        var store = new StrategyRunStore();
        await store.RecordRunAsync(BuildFundScopedRun("run-fund-ops"));
        if (includeSecondRun)
        {
            await store.RecordRunAsync(BuildFundScopedRun("run-partial-outage"));
        }

        var portfolioReadService = new PortfolioReadService(lookup);
        var ledgerReadService = new LedgerReadService(lookup);
        var runReadService = new StrategyRunReadService(store, portfolioReadService, ledgerReadService);
        var workspaceService = new StrategyRunWorkspaceService(store, runReadService, fundContext);

        var fundAccountService = new InMemoryFundAccountService();
        var fundId = ToFundId("alpha-fund");
        var entityId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var sleeveId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var vehicleId = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var accountId = Guid.Parse("44444444-4444-4444-4444-444444444444");

        await fundAccountService.CreateAccountAsync(new CreateAccountRequest(
            AccountId: accountId,
            AccountType: AccountTypeDto.Custody,
            AccountCode: "CUST-001",
            DisplayName: "Primary Custody",
            BaseCurrency: "USD",
            EffectiveFrom: DateTimeOffset.UtcNow.AddDays(-10),
            CreatedBy: "test",
            EntityId: entityId,
            FundId: fundId,
            SleeveId: sleeveId,
            VehicleId: vehicleId,
            Institution: "Northern Trust"));
        await fundAccountService.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
            AccountId: accountId,
            AsOfDate: new DateOnly(2026, 3, 21),
            Currency: "USD",
            CashBalance: 750m,
            Source: "test",
            RecordedBy: "test",
            SecuritiesMarketValue: 250m));
        // Supply a matching bank closing balance so the cash check is genuinely Matched;
        // without independent evidence reconciliation now reports Unverified exception rows.
        var bankBatchId = Guid.NewGuid();
        await fundAccountService.IngestBankStatementAsync(new IngestBankStatementRequest(
            BatchId: bankBatchId,
            AccountId: accountId,
            StatementDate: new DateOnly(2026, 3, 21),
            BankName: "Northern Trust",
            Notes: null,
            Lines:
            [
                new BankStatementLineDto(
                    LineId: Guid.NewGuid(),
                    BatchId: bankBatchId,
                    AccountId: accountId,
                    TransactionDate: new DateOnly(2026, 3, 21),
                    ValueDate: new DateOnly(2026, 3, 21),
                    Amount: 750m,
                    Currency: "USD",
                    TransactionType: "Deposit",
                    Description: "Opening funding",
                    Reference: null,
                    ClosingBalance: 750m),
            ],
            LoadedBy: "test"));
        await fundAccountService.ReconcileAccountAsync(new ReconcileAccountRequest(
            AccountId: accountId,
            AsOfDate: new DateOnly(2026, 3, 21),
            RequestedBy: "test"));

        var apiClient = apiClientOverride ?? new FakeWorkstationReconciliationApiClient(
        [
            new ReconciliationBreakQueueItem(
                BreakId: "run-fund-ops:open-large",
                RunId: "run-fund-ops",
                StrategyName: "Reconciliation Strategy",
                Category: ReconciliationBreakCategory.AmountMismatch,
                Status: ReconciliationBreakQueueStatus.Open,
                Variance: 25m,
                Reason: "Large amount mismatch remains open.",
                AssignedTo: null,
                DetectedAt: new DateTimeOffset(2026, 3, 21, 16, 40, 0, TimeSpan.Zero),
                LastUpdatedAt: new DateTimeOffset(2026, 3, 21, 16, 40, 0, TimeSpan.Zero),
                Severity: ReconciliationBreakSeverity.High,
                ExceptionRoute: "fund-ops-review",
                ToleranceProfileId: "price-variance-ops",
                ToleranceBand: 100m,
                RequiredSignoffRole: "Fund operations lead",
                SignoffStatus: "pending-signoff",
                BreakExplanation: new ReconciliationBreakExplanationDto(
                    Summary: "Broker statement amount mismatch requires controller review.",
                    SourceSystems: ["broker", "Meridian ledger"],
                    ProbableCause: "Broker provider market value could not be matched to retained ledger support.",
                    LedgerImpact: "Securities value and cash close readiness remain blocked by USD 25.",
                    SuggestedNextAction: "Attach broker statement evidence and review the ledger posting before sign-off.",
                    EvidenceLinks: ["/api/workstation/reconciliation/statement-runs/run-fund-ops#row-open-large", "statement-hash:open-large"])),
            new ReconciliationBreakQueueItem(
                BreakId: "run-fund-ops:reviewed-gap",
                RunId: "run-fund-ops",
                StrategyName: "Reconciliation Strategy",
                Category: ReconciliationBreakCategory.TimingMismatch,
                Status: ReconciliationBreakQueueStatus.InReview,
                Variance: 40m,
                Reason: "Statement ingestion is still under review.",
                AssignedTo: "desktop-user",
                DetectedAt: new DateTimeOffset(2026, 3, 21, 16, 41, 0, TimeSpan.Zero),
                LastUpdatedAt: new DateTimeOffset(2026, 3, 21, 16, 45, 0, TimeSpan.Zero),
                ReviewedBy: "desktop-user",
                ReviewedAt: new DateTimeOffset(2026, 3, 21, 16, 45, 0, TimeSpan.Zero),
                Severity: ReconciliationBreakSeverity.Medium,
                ExceptionRoute: "fund-ops-review",
                ToleranceProfileId: "price-variance-ops",
                ToleranceBand: 60m,
                RequiredSignoffRole: "Fund operations lead",
                SignoffStatus: "pending-signoff"),
            new ReconciliationBreakQueueItem(
                BreakId: "run-fund-ops:open-small",
                RunId: "run-fund-ops",
                StrategyName: "Reconciliation Strategy",
                Category: ReconciliationBreakCategory.MissingLedgerCoverage,
                Status: ReconciliationBreakQueueStatus.Open,
                Variance: 5m,
                Reason: "A smaller ledger-only mismatch is still open.",
                AssignedTo: null,
                DetectedAt: new DateTimeOffset(2026, 3, 21, 16, 42, 0, TimeSpan.Zero),
                LastUpdatedAt: new DateTimeOffset(2026, 3, 21, 16, 42, 0, TimeSpan.Zero),
                Severity: ReconciliationBreakSeverity.Low,
                ExceptionRoute: "ledger-coverage-review",
                ToleranceProfileId: "ledger-coverage-ops",
                ToleranceBand: 10m,
                RequiredSignoffRole: "Fund operations lead",
                SignoffStatus: "signed-off")
        ],
        [
            BuildStrategyDetail("run-fund-ops")
        ]);

        // The summary read service consumes the same workstation API client as the break
        // queue so both halves of the workbench share one source of truth.
        var reconciliationReadService = new ReconciliationReadService(
            workspaceService,
            apiClient);

        var service = new FundReconciliationWorkbenchService(
            reconciliationReadService,
            fundAccountService,
            workspaceService,
            apiClient);

        return new WorkbenchContext(service, fundAccountService, accountId);
    }

    [Fact]
    public void StrategyMeasures_PreserveQuantityBasisUnitsToleranceAndUnavailableEvidence()
    {
        var item = BuildStrategyDetail("run-typed").Breaks[0] with
        {
            Measures =
            [
                new(ReconciliationBreakMeasureKindDto.Quantity, 12.5m, 10m, -2.5m, 0.0001m, "shares"),
                new(ReconciliationBreakMeasureKindDto.CostBasis, 1250m, null, null, 0.01m, "USD",
                    "Canonical lot basis was not retained.")
            ]
        };

        var rows = FundReconciliationWorkbenchService.MapStrategyBreakMeasures(item, "EUR", highlighted: true);

        rows.Should().HaveCount(2);
        rows[0].CheckLabel.Should().EndWith("Quantity");
        rows[0].ExpectedAmountText.Should().Be("12.5 shares");
        rows[0].VarianceText.Should().Be("-2.5 shares");
        rows[0].ToleranceText.Should().Be("0.0001 shares");
        rows[0].IsHighlighted.Should().BeTrue();
        rows[1].CheckLabel.Should().EndWith("Cost basis");
        rows[1].ExpectedAmountText.Should().Be("1250 USD");
        rows[1].ActualAmountText.Should().Be("Unavailable");
        rows[1].VarianceText.Should().Be("Unavailable");
        rows[1].Reason.Should().Contain("Canonical lot basis was not retained.");
        rows[1].ExpectedAsOfText.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void StrategyMatchedMeasures_KeepNativeUnitsAndTolerance()
    {
        var item = BuildStrategyDetail("run-typed").Matches[0] with
        {
            Measures = [new(ReconciliationBreakMeasureKindDto.Quantity, 12.5m, 12.5m, 0m, 0.0001m, "Shares (multiplier 1)")]
        };

        var row = FundReconciliationWorkbenchService.MapStrategyMatchMeasures(item, "USD").Single();

        row.StatusLabel.Should().Be("Matched");
        row.CheckLabel.Should().EndWith("Quantity");
        row.ExpectedAmountText.Should().Be("12.5 Shares (multiplier 1)");
        row.ActualAmountText.Should().Be("12.5 Shares (multiplier 1)");
        row.ToleranceText.Should().Be("0.0001 Shares (multiplier 1)");
        row.ExpectedAmountText.Should().NotContain("USD");
    }

    [Fact]
    public void QueueVariance_UsesRetainedNativeUnitAndSuppressesIncomparableResidual()
    {
        var item = new ReconciliationBreakQueueItem("typed", "run", "Strategy",
            ReconciliationBreakCategory.AmountMismatch, ReconciliationBreakQueueStatus.Open,
            999m, "Review native units.", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            Measures: [new(ReconciliationBreakMeasureKindDto.Quantity, 10m, 12.5m, 2.5m, 0.0001m, "Shares")]);

        FundReconciliationWorkbenchService.FormatQueueVariance(item).Should().Be("2.5 Shares");
        item = item with { Measures = [item.Measures![0] with { UnavailableReason = "Native units disagree." }] };
        FundReconciliationWorkbenchService.FormatQueueVariance(item).Should().Be("Unavailable");
    }

    [Fact]
    public async Task StrategySummary_WithQuantityBreak_DoesNotReportAScalarCurrencyTotal()
    {
        var detail = BuildStrategyDetail("run-fund-ops");
        detail = detail with { Breaks = [detail.Breaks[0] with
        {
            Measures = [new(ReconciliationBreakMeasureKindDto.Quantity, 10m, 12.5m, 2.5m, 0.0001m, "Shares")]
        }] };
        var context = await CreateContextAsync(new FakeWorkstationReconciliationApiClient(runDetails: [detail]));

        var snapshot = await context.Service.GetSnapshotAsync("alpha-fund");

        snapshot.Summary.ComparableBreakAmountTotal.Should().BeNull();
        snapshot.Summary.BreakAmountCurrency.Should().BeNull();
        snapshot.Summary.BreakAmountUnavailableReason.Should().NotBeNullOrWhiteSpace();
        snapshot.RunRows.Should().ContainSingle(row => row.BreakAmountText == "Unavailable");
        var expanded = await context.Service.GetRunDetailAsync(snapshot.RunRows.Single(), "USD");
        expanded!.BreakAmountDisplayOverride.Should().Be("Unavailable");
    }

    [Fact]
    public void MonetarySummary_RequiresRetainedCurrencyAndKeepsEmptyPopulationDistinct()
    {
        FundReconciliationWorkbenchService.FormatMonetaryTotal(100m, null, null).Should().Be("Unavailable");
        FundReconciliationWorkbenchService.FormatMonetaryTotal(null, null, "Currencies disagree.").Should().Be("Unavailable");
        FundReconciliationWorkbenchService.FormatMonetaryTotal(0m, null, null).Should().Be("No monetary breaks");
        FundReconciliationWorkbenchService.FormatMonetaryTotal(100m, "EUR", null).Should().Contain("EUR");
    }

    [Fact]
    public void WorkspaceQueue_DoesNotPresentQuantityOrUnknownScalarAsMoneyAtRisk()
    {
        var summary = new ReconciliationSummary(1, 1, 999m, []);
        var item = AccountingWorkspacePresentationService.BuildReconciliationQueue(summary, null)[0];
        item.Detail.Should().Contain("monetary total is unavailable");
        item.Detail.Should().NotContain("999").And.NotContain("at risk");
        summary = summary with { ComparableBreakAmountTotal = 50m, BreakAmountCurrency = "EUR" };
        item = AccountingWorkspacePresentationService.BuildReconciliationQueue(summary, null)[0];
        item.Detail.Should().Contain("EUR").And.Contain("50");
    }

    private static Guid ToFundId(string fundProfileId)
        => new(MD5.HashData(Encoding.UTF8.GetBytes(fundProfileId.Trim())));

    private static ReconciliationRunDetail BuildStrategyDetail(string runId)
        => new(
            Summary: new ReconciliationRunSummary(
                ReconciliationRunId: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                RunId: runId,
                CreatedAt: new DateTimeOffset(2026, 3, 21, 16, 50, 0, TimeSpan.Zero),
                PortfolioAsOf: new DateTimeOffset(2026, 3, 21, 16, 30, 0, TimeSpan.Zero),
                LedgerAsOf: new DateTimeOffset(2026, 3, 21, 16, 31, 0, TimeSpan.Zero),
                MatchCount: 2,
                BreakCount: 3,
                OpenBreakCount: 2,
                HasTimingDrift: false,
                AmountTolerance: 0.01m,
                MaxAsOfDriftMinutes: 5,
                SecurityIssueCount: 1,
                HasSecurityCoverageIssues: true),
            Matches:
            [
                new ReconciliationMatchDto(
                    CheckId: "cash-balance",
                    Label: "Cash balance",
                    ExpectedSource: "Ledger",
                    ActualSource: "Portfolio",
                    ExpectedAmount: 750m,
                    ActualAmount: 750m,
                    Variance: 0m,
                    ExpectedAsOf: new DateTimeOffset(2026, 3, 21, 16, 30, 0, TimeSpan.Zero),
                    ActualAsOf: new DateTimeOffset(2026, 3, 21, 16, 30, 0, TimeSpan.Zero))
            ],
            Breaks:
            [
                new ReconciliationBreakDto(
                    CheckId: "open-large",
                    Label: "TSLA market value",
                    Category: ReconciliationBreakCategory.AmountMismatch,
                    Status: ReconciliationBreakStatus.Open,
                    MissingSource: "Portfolio",
                    ExpectedAmount: 150m,
                    ActualAmount: 125m,
                    Variance: 25m,
                    Severity: ReconciliationBreakSeverity.High,
                    Reason: "Broker statement has not been normalized yet.",
                    ExpectedAsOf: new DateTimeOffset(2026, 3, 21, 16, 30, 0, TimeSpan.Zero),
                    ActualAsOf: new DateTimeOffset(2026, 3, 21, 16, 29, 0, TimeSpan.Zero)),
                new ReconciliationBreakDto(
                    CheckId: "reviewed-gap",
                    Label: "Timing drift",
                    Category: ReconciliationBreakCategory.TimingMismatch,
                    Status: ReconciliationBreakStatus.Investigating,
                    MissingSource: "Ledger",
                    ExpectedAmount: 50m,
                    ActualAmount: 10m,
                    Variance: 40m,
                    Severity: ReconciliationBreakSeverity.Medium,
                    Reason: "Statement timestamp drift exceeds tolerance.",
                    ExpectedAsOf: new DateTimeOffset(2026, 3, 21, 16, 30, 0, TimeSpan.Zero),
                    ActualAsOf: new DateTimeOffset(2026, 3, 21, 16, 00, 0, TimeSpan.Zero)),
                new ReconciliationBreakDto(
                    CheckId: "open-small",
                    Label: "Ledger coverage",
                    Category: ReconciliationBreakCategory.MissingLedgerCoverage,
                    Status: ReconciliationBreakStatus.Open,
                    MissingSource: "Ledger",
                    ExpectedAmount: 25m,
                    ActualAmount: 20m,
                    Variance: 5m,
                    Severity: ReconciliationBreakSeverity.Low,
                    Reason: "Ledger posting is late.",
                    ExpectedAsOf: new DateTimeOffset(2026, 3, 21, 16, 30, 0, TimeSpan.Zero),
                    ActualAsOf: new DateTimeOffset(2026, 3, 21, 16, 28, 0, TimeSpan.Zero))
            ],
            SecurityCoverageIssues:
            [
                new ReconciliationSecurityCoverageIssueDto(
                    Source: "Portfolio",
                    Symbol: "TSLA",
                    AccountName: "Primary Custody",
                    Reason: "Security Master coverage is missing.")
            ]);

    private static StrategyRunEntry BuildFundScopedRun(string runId)
    {
        var startedAt = new DateTimeOffset(2026, 3, 21, 16, 0, 0, TimeSpan.Zero);
        var completedAt = startedAt.AddMinutes(30);
        var positions = new Dictionary<string, Position>(StringComparer.OrdinalIgnoreCase)
        {
            ["AAPL"] = new("AAPL", 10, 40m, 0m, 0m),
            ["TSLA"] = new("TSLA", -5, 30m, 0m, 0m)
        };
        var accountSnapshot = new FinancialAccountSnapshot(
            AccountId: BacktestDefaults.DefaultBrokerageAccountId,
            DisplayName: "Primary Brokerage",
            Kind: FinancialAccountKind.Brokerage,
            Institution: "Simulated Broker",
            Cash: 750m,
            MarginBalance: 0m,
            LongMarketValue: 400m,
            ShortMarketValue: -150m,
            Equity: 1_000m,
            Positions: positions,
            Rules: new FinancialAccountRules());
        var snapshot = new PortfolioSnapshot(
            Timestamp: completedAt,
            Date: DateOnly.FromDateTime(completedAt.UtcDateTime),
            Cash: 750m,
            MarginBalance: 0m,
            LongMarketValue: 400m,
            ShortMarketValue: -150m,
            TotalEquity: 1_000m,
            DailyReturn: 0m,
            Positions: positions,
            Accounts: new Dictionary<string, FinancialAccountSnapshot>(StringComparer.OrdinalIgnoreCase)
            {
                [accountSnapshot.AccountId] = accountSnapshot
            },
            DayCashFlows: []);

        var request = new BacktestRequest(
            From: new DateOnly(2026, 3, 20),
            To: new DateOnly(2026, 3, 21),
            Symbols: ["AAPL", "TSLA"],
            InitialCash: 1_000m,
            DataRoot: "./data");
        var metrics = new BacktestMetrics(
            InitialCapital: 1_000m,
            FinalEquity: 1_000m,
            GrossPnl: 0m,
            NetPnl: 0m,
            TotalReturn: 0m,
            AnnualizedReturn: 0m,
            SharpeRatio: 0d,
            SortinoRatio: 0d,
            CalmarRatio: 0d,
            MaxDrawdown: 0m,
            MaxDrawdownPercent: 0m,
            MaxDrawdownRecoveryDays: 0,
            ProfitFactor: 1d,
            WinRate: 1d,
            TotalTrades: 0,
            WinningTrades: 0,
            LosingTrades: 0,
            TotalCommissions: 0m,
            TotalMarginInterest: 0m,
            TotalShortRebates: 0m,
            Xirr: 0d,
            SymbolAttribution: new Dictionary<string, SymbolAttribution>());
        var result = new BacktestResult(
            Request: request,
            Universe: new HashSet<string>(["AAPL", "TSLA"], StringComparer.OrdinalIgnoreCase),
            Snapshots: [snapshot],
            CashFlows: [],
            Fills: [],
            Metrics: metrics,
            Ledger: CreateLedger(),
            ElapsedTime: TimeSpan.FromMinutes(30),
            TotalEventsProcessed: 100);

        return StrategyRunEntry.Start("recon-strategy", "Reconciliation Strategy", RunType.Backtest) with
        {
            RunId = runId,
            StartedAt = startedAt,
            EndedAt = completedAt,
            Metrics = result,
            DatasetReference = "dataset/us/equities",
            FeedReference = "synthetic:equities",
            PortfolioId = "recon-portfolio",
            LedgerReference = "recon-ledger",
            AuditReference = $"audit-{runId}",
            FundProfileId = "alpha-fund",
            FundDisplayName = "Alpha Fund"
        };
    }

    private static IReadOnlyLedger CreateLedger()
    {
        var ledger = new global::Meridian.Ledger.Ledger();
        PostBalancedEntry(ledger, new DateTimeOffset(2026, 3, 21, 16, 0, 0, TimeSpan.Zero), "Initial capital",
        [
            (LedgerAccounts.Cash, 1_000m, 0m),
            (LedgerAccounts.CapitalAccount, 0m, 1_000m)
        ]);
        PostBalancedEntry(ledger, new DateTimeOffset(2026, 3, 21, 16, 10, 0, 0, TimeSpan.Zero), "Buy AAPL",
        [
            (LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("AAPL")), 400m, 0m),
            (LedgerAccounts.Cash, 0m, 400m)
        ]);
        PostBalancedEntry(ledger, new DateTimeOffset(2026, 3, 21, 16, 20, 0, 0, TimeSpan.Zero), "Open TSLA short",
        [
            (LedgerAccounts.Cash, 150m, 0m),
            (LedgerAccounts.ShortSecuritiesPayable(LedgerSecurityKey.Unresolved("TSLA")), 0m, 150m)
        ]);
        return ledger;
    }

    private static void PostBalancedEntry(
        global::Meridian.Ledger.Ledger ledger,
        DateTimeOffset timestamp,
        string description,
        IReadOnlyList<(LedgerAccount Account, decimal Debit, decimal Credit)> lines)
    {
        var journalId = Guid.NewGuid();
        var ledgerLines = lines
            .Select(line => new LedgerEntry(
                Guid.NewGuid(),
                journalId,
                timestamp,
                line.Account,
                line.Debit,
                line.Credit,
                description))
            .ToArray();
        ledger.Post(new JournalEntry(journalId, timestamp, description, ledgerLines));
    }

    private sealed class StubSecurityReferenceLookup : ISecurityReferenceLookup
    {
        private readonly Dictionary<string, WorkstationSecurityReference> _references = new(StringComparer.OrdinalIgnoreCase);

        public void Register(string symbol, WorkstationSecurityReference reference)
        {
            _references[symbol] = reference;
        }

        public Task<WorkstationSecurityReference?> GetBySymbolAsync(string symbol, CancellationToken ct = default)
        {
            _references.TryGetValue(symbol, out var reference);
            return Task.FromResult<WorkstationSecurityReference?>(reference);
        }
    }

    private sealed class UnavailableWorkstationReconciliationApiClient : IWorkstationReconciliationApiClient
    {
        public Task<ReconciliationCalibrationSummaryDto?> GetCalibrationSummaryAsync(CancellationToken ct = default)
            => Task.FromException<ReconciliationCalibrationSummaryDto?>(new InvalidOperationException("Workstation API is offline."));

        public Task<IReadOnlyList<ReconciliationBreakQueueItem>?> GetBreakQueueAsync(CancellationToken ct = default)
            => Task.FromException<IReadOnlyList<ReconciliationBreakQueueItem>?>(new InvalidOperationException("Workstation API is offline."));

        public Task<IReadOnlyList<StatementRunSummaryDto>> GetStatementRunsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<StatementRunSummaryDto>>([]);

        public Task<StatementRunSummaryDto?> GetStatementRunAsync(string runId, CancellationToken ct = default)
            => Task.FromResult<StatementRunSummaryDto?>(null);

        public Task<IReadOnlyList<StatementRunExceptionDto>> GetStatementExceptionsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<StatementRunExceptionDto>>([]);

        public Task<IReadOnlyList<StatementBreakDto>> GetOpenStatementBreaksAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<StatementBreakDto>>([]);

        public Task<IReadOnlyList<ReconciliationCaseSummaryDto>> GetOpenReconciliationCasesAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ReconciliationCaseSummaryDto>>([]);

        public Task<IReadOnlyList<ReconciliationQueueAccountStatusDto>> GetReconciliationQueueStatusAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ReconciliationQueueAccountStatusDto>>([]);

        public Task<ReconciliationRunDetail?> GetLatestRunDetailAsync(string runId, CancellationToken ct = default)
            => Task.FromException<ReconciliationRunDetail?>(new InvalidOperationException("Workstation API is offline."));

        public Task<ReconciliationRunDetail?> GetRunDetailAsync(string reconciliationRunId, CancellationToken ct = default)
            => Task.FromException<ReconciliationRunDetail?>(new InvalidOperationException("Workstation API is offline."));

        public Task<WorkstationReconciliationActionResult> ReviewBreakAsync(
            string breakId,
            ReviewReconciliationBreakRequest request,
            CancellationToken ct = default)
            => Task.FromException<WorkstationReconciliationActionResult>(new InvalidOperationException("Workstation API is offline."));

        public Task<WorkstationReconciliationActionResult> ResolveBreakAsync(
            string breakId,
            ResolveReconciliationBreakRequest request,
            CancellationToken ct = default)
            => Task.FromException<WorkstationReconciliationActionResult>(new InvalidOperationException("Workstation API is offline."));

        public Task<ReconciliationTaxonomySnapshot?> GetCaseTaxonomyAsync(CancellationToken ct = default)
            => Task.FromException<ReconciliationTaxonomySnapshot?>(new InvalidOperationException("Workstation API is offline."));

        public Task<WorkstationReconciliationActionResult> ApplyCaseworkAsync(
            string breakId,
            string routeTemplate,
            ReconciliationCaseworkCommand command,
            CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<Meridian.Strategies.Services.ReconciliationBreakQueueAuditEvent>?> GetAuditHistoryAsync(string breakId, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    private sealed record WorkbenchContext(
        FundReconciliationWorkbenchService Service, InMemoryFundAccountService FundAccountService, Guid AccountId);
}
#endif
