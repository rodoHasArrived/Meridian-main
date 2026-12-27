using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reporting;
using Meridian.Contracts.Workstation;
using Meridian.Reporting;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Meridian.Wpf.Features.Reporting;

namespace Meridian.Wpf.Tests.Features.Reporting;

public sealed class ReportingGovernanceWorkbenchViewModelTests
{
    [Fact]
    public void ApprovalReviewBindingText_NamesTheRetainedReviewTheCheckerApprovedAgainst()
    {
        var checker = new ReportingGovernanceAuthorityDto("checker@example.test", "tenant", "org", "company", [], "HumanOperator", "approve", []);
        var reviewId = new string('c', 64);
        var bound = new ReportingGovernanceApprovalDto(checker, DateTimeOffset.Parse("2026-07-01T12:00:00Z"), "note",
            "note", new ReportingGovernanceReviewEvidenceDto(reviewId, 7, "WithinTolerance", "income-policy@2"));

        var text = ReportingGovernanceWorkbenchViewModel.ApprovalReviewBindingText(bound);

        text.Should().Contain("of version 7").And.Contain("WithinTolerance").And.Contain("income-policy@2").And.NotContain(reviewId);
        ReportingGovernanceWorkbenchViewModel.ApprovalReviewBindingText(bound with { ReviewEvidence = null })
            .Should().Be("no review evidence bound to this approval");
    }

    [Fact]
    public async Task Approval_LoadsAndBindsTheExactCurrentReviewThenReopensItsRetainedCopy()
    {
        var client = new FakeReportingGovernanceApiClient { GovernedRun = BuildRun("InReview", 3) };
        var reviewId = new string('a', 64);
        client.CurrentReview = BuildReview("run-42", 3, new string('e', 64), reviewId);
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = "run-42";

        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);

        viewModel.ReviewEvidenceStatusText.Should().Contain("version 3");
        viewModel.ReviewLines.Should().ContainSingle().Which.Variance.Should().Be("5.00");
        viewModel.ApprovalDecisionNote = "Reviewed retained comparison.";
        viewModel.ApproveCommand.CanExecute(null).Should().BeTrue();

        await viewModel.ApproveCommand.ExecuteAsync(null);

        client.ApprovedReviewEvidenceId.Should().Be(reviewId);
        client.RetainedReviewReads.Should().ContainSingle().Which.Should().Be(("run-42", reviewId));
        viewModel.ReviewEvidenceStatusText.Should().Contain("exact retained review of version 3");
        viewModel.ReviewLines.Should().ContainSingle().Which.Current.Should().Be("105.00");
    }

    [Fact]
    public async Task ApprovalReviewUnavailable_DisablesApprovalAndCanRecoverByRefreshingReview()
    {
        var client = new FakeReportingGovernanceApiClient
        {
            GovernedRun = BuildRun("InReview", 3),
            CurrentReviewFailure = ApiResponse<ReportingRunReview>.Fail("review store unavailable", 503)
        };
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = "run-42";

        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);
        viewModel.ApprovalDecisionNote = "Reviewed retained comparison.";

        viewModel.ApproveCommand.CanExecute(null).Should().BeFalse();
        viewModel.ReviewEvidenceStatusText.Should().Contain("review store unavailable");

        client.CurrentReviewFailure = null;
        await viewModel.RefreshReviewCommand.ExecuteAsync(null);

        viewModel.ApproveCommand.CanExecute(null).Should().BeTrue();
        viewModel.HasError.Should().BeFalse();
    }

    [Fact]
    public async Task Approval_RetainedReviewReadFailurePreservesCommittedApprovalAndCanRecover()
    {
        var client = new FakeReportingGovernanceApiClient
        {
            GovernedRun = BuildRun("InReview", 3),
            RetainedReviewFailure = ApiResponse<ReportingRunReview>.Fail("review store unavailable", 503)
        };
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = "run-42";
        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);
        viewModel.ApprovalDecisionNote = "Reviewed retained comparison.";

        await viewModel.ApproveCommand.ExecuteAsync(null);

        client.TransitionCalls.Should().ContainSingle().Which.Should().Be("approve:3");
        viewModel.CurrentRun!.GovernanceState.Should().Be("Approved");
        viewModel.HasError.Should().BeFalse();
        viewModel.StatusText.Should().Contain("Approved").And.NotContain("failed");
        viewModel.ReviewEvidenceStatusText.Should().Contain("review store unavailable");
        viewModel.ReviewLines.Should().BeEmpty();
        viewModel.ApproveCommand.CanExecute(null).Should().BeFalse();

        client.RetainedReviewFailure = null;
        await viewModel.RefreshReviewCommand.ExecuteAsync(null);

        viewModel.ReviewEvidenceStatusText.Should().Contain("exact retained review");
        viewModel.ReviewLines.Should().ContainSingle();
    }

    [Fact]
    public async Task ReleasedRun_ReviewReadFailureStillLoadsDistributionHistory()
    {
        var binding = new ReportingGovernanceReviewEvidenceDto(new string('a', 64), 3, "WithinTolerance", "policy");
        var client = new FakeReportingGovernanceApiClient
        {
            GovernedRun = BuildRun("Released", 5, reviewEvidence: binding),
            RetainedReviewFailure = ApiResponse<ReportingRunReview>.Fail("review store unavailable", 503)
        };
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = "run-42";

        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);

        viewModel.HasError.Should().BeFalse();
        viewModel.StatusText.Should().Contain("Loaded run-42");
        viewModel.ReviewEvidenceStatusText.Should().Contain("review store unavailable");
        viewModel.HasDistributionCapabilities.Should().BeTrue();
        client.DeliveryHistoryReads.Should().Be(1);
        client.AccessGrantHistoryReads.Should().Be(1);
    }

    [Fact]
    public async Task ReviewWithUnavailableSourceEvidence_DoesNotClaimNoRevisions()
    {
        var client = new FakeReportingGovernanceApiClient
        {
            GovernedRun = BuildRun("InReview", 3),
            CurrentReview = BuildReview("run-42", 3, new string('e', 64), new string('a', 64)) with
            {
                SourceChanges = [],
                UnavailableReasons = ["Certified dataset rows are unavailable."]
            }
        };
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = "run-42";

        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);

        viewModel.ReviewSourceChangesStatusText.Should().Contain("check evidence availability").And.NotBe("No certified dataset revisions.");
        viewModel.ReviewUnavailableReasons.Should().Contain("Certified dataset rows are unavailable.");
    }

    [Fact]
    public async Task ApprovalReviewForAnotherVersion_IsRejectedAndCannotAuthorizeApproval()
    {
        var client = new FakeReportingGovernanceApiClient { GovernedRun = BuildRun("InReview", 3) };
        client.CurrentReview = BuildReview("run-42", 2, new string('e', 64), new string('a', 64));
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = "run-42";

        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);
        viewModel.ApprovalDecisionNote = "Reviewed retained comparison.";

        viewModel.ReviewEvidenceStatusText.Should().Contain("current governed run version");
        viewModel.HasError.Should().BeFalse();
        viewModel.ApproveCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task ApprovedRunWithoutBoundReview_DoesNotSubstituteTheCurrentComparison()
    {
        var client = new FakeReportingGovernanceApiClient { GovernedRun = BuildRun("Approved", 4) };
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = "run-42";

        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);

        client.CurrentReviewReads.Should().BeEmpty();
        client.RetainedReviewReads.Should().BeEmpty();
        viewModel.ReviewEvidenceStatusText.Should().Contain("did not bind retained review evidence");
        viewModel.ReviewLines.Should().BeEmpty();
    }

    [Fact]
    public async Task AssessReadiness_RoundTripsEveryDesktopRunParameterThroughSharedContract()
    {
        var client = new FakeReportingGovernanceApiClient();
        var viewModel = CreateConfiguredViewModel(client);
        var instrumentId = Guid.Parse("d23f8d2d-86d2-488e-9b06-5d69df9d7b2e");
        var positionId = Guid.Parse("4493f350-2892-4e6e-a42e-929eeb83a573");
        viewModel.TemplateName = "board-governance-packet";
        viewModel.TemplateVersion = 3;
        viewModel.EntityScopeKind = ReportingEntityScopeKindDto.Portfolio;
        viewModel.EntityId = "entity-7";
        viewModel.PortfolioId = "portfolio-4";
        viewModel.InvestorId = "investor-2";
        viewModel.DimensionOverridesText = $"StrategyId=strategy-1;CostCenterId=cost-8;InstrumentId={instrumentId:D};PositionId={positionId:D};gl.Project=project-9";
        viewModel.PeriodId = "2026-Q2";
        viewModel.AsOfDateText = "2026-06-30";
        viewModel.LedgerBookIdText = "8b8cacd6-f013-40bb-912e-fc250b8d7691";
        viewModel.LedgerBookCode = "gaap-primary";
        viewModel.AccountingBasis = ReportingAccountingBasisDto.Management;
        viewModel.PresentationCurrency = "eur";
        viewModel.ConsolidationLevel = ReportingConsolidationLevelDto.Portfolio;
        viewModel.OutputFormat = ReportingOutputFormatDto.EvidenceVault;
        viewModel.Finality = ReportingFinalityDto.Final;
        viewModel.IncludeSupportingSchedules = false;
        viewModel.IncludeEvidenceAppendix = true;
        viewModel.TemplateParametersText = "audience=board;riskMode=full";

        await viewModel.AssessReadinessCommand.ExecuteAsync(null);

        client.LastReadinessRequest.Should().NotBeNull();
        var request = client.LastReadinessRequest!;
        request.Template.Should().Be(new VersionedReportTemplateIdDto("board-governance-packet", 3));
        request.DatasetRows.Should().BeNull();
        request.DatasetSourceId.Should().BeNull();
        request.RequestedBy.Should().BeNull();
        request.JobId.Should().BeNull();
        request.AllowRestatement.Should().BeFalse();

        request.Parameters.Should().NotBeNull();
        var parameters = request.Parameters!;
        parameters.Scope.FundProfileId.Should().Be("fund-atlas");
        parameters.Scope.EntityScopeKind.Should().Be(ReportingEntityScopeKindDto.Portfolio);
        parameters.Scope.EntityId.Should().Be("entity-7");
        parameters.Scope.PortfolioId.Should().Be("portfolio-4");
        parameters.Scope.InvestorId.Should().Be("investor-2");
        parameters.Scope.Dimensions!.FundId.Should().Be("fund-atlas");
        parameters.Scope.Dimensions.StrategyId.Should().Be("strategy-1");
        parameters.Scope.Dimensions.CostCenterId.Should().Be("cost-8");
        parameters.Scope.Dimensions.InstrumentId.Should().Be(instrumentId);
        parameters.Scope.Dimensions.PositionId.Should().Be(positionId);
        parameters.Scope.Dimensions.ExternalGlDimensions.Should().Contain("Project", "project-9");
        parameters.Scope.Dimensions.BookId.Should().Be("8b8cacd6-f013-40bb-912e-fc250b8d7691");
        parameters.PeriodId.Should().Be("2026-Q2");
        parameters.AsOfDate.Should().Be(new DateOnly(2026, 6, 30));
        parameters.LedgerBook.LedgerBookId.Should().Be(Guid.Parse("8b8cacd6-f013-40bb-912e-fc250b8d7691"));
        parameters.LedgerBook.LedgerBookCode.Should().Be("gaap-primary");
        parameters.AccountingBasis.Should().Be(ReportingAccountingBasisDto.Management);
        parameters.PresentationCurrency.Should().Be("EUR");
        parameters.ConsolidationLevel.Should().Be(ReportingConsolidationLevelDto.Portfolio);
        parameters.OutputFormat.Should().Be(ReportingOutputFormatDto.EvidenceVault);
        parameters.Finality.Should().Be(ReportingFinalityDto.Final);
        parameters.IncludeSupportingSchedules.Should().BeFalse();
        parameters.IncludeEvidenceAppendix.Should().BeTrue();
        parameters.TemplateParameters.Should().Contain("audience", "board").And.Contain("riskMode", "full");
        viewModel.Readiness.Should().NotBeNull();
    }

    [Fact]
    public void RunRequest_CodeOnlyBookSelection_LeavesImmutableDimensionBookIdForServerResolution()
    {
        var viewModel = CreateConfiguredViewModel(new FakeReportingGovernanceApiClient());
        viewModel.LedgerBookIdText = string.Empty;
        viewModel.LedgerBookCode = "gaap-primary";

        var built = viewModel.TryBuildRunRequest(out var request, out var error);

        built.Should().BeTrue(error);
        request.Should().NotBeNull();
        request!.Parameters!.LedgerBook.LedgerBookId.Should().BeNull();
        request.Parameters.LedgerBook.LedgerBookCode.Should().Be("gaap-primary");
        request.Parameters.Scope.Dimensions!.BookId.Should().BeNull();
    }

    [Fact]
    public void RunRequest_ExplicitBookIdAndCode_NormalizesImmutableDimensionBookId()
    {
        var ledgerBookId = Guid.Parse("8B8CACD6-F013-40BB-912E-FC250B8D7691");
        var viewModel = CreateConfiguredViewModel(new FakeReportingGovernanceApiClient());
        viewModel.LedgerBookIdText = ledgerBookId.ToString("B").ToUpperInvariant();
        viewModel.LedgerBookCode = "gaap-primary";
        viewModel.DimensionOverridesText = $"BookId={ledgerBookId:B}";

        var built = viewModel.TryBuildRunRequest(out var request, out var error);

        built.Should().BeTrue(error);
        request.Should().NotBeNull();
        request!.Parameters!.LedgerBook.LedgerBookId.Should().Be(ledgerBookId);
        request.Parameters.Scope.Dimensions!.BookId.Should().Be(ledgerBookId.ToString("D"));
    }

    [Fact]
    public void RunRequest_InvalidExplicitBookIdOverride_IsRejected()
    {
        var viewModel = CreateConfiguredViewModel(new FakeReportingGovernanceApiClient());
        viewModel.DimensionOverridesText = "BookId=primary-book";

        var built = viewModel.TryBuildRunRequest(out var request, out var error);

        built.Should().BeFalse();
        request.Should().BeNull();
        error.Should().Be("BookId must be a valid GUID.");
    }

    [Fact]
    public void RunRequest_MismatchedExplicitBookIdOverride_IsRejected()
    {
        var viewModel = CreateConfiguredViewModel(new FakeReportingGovernanceApiClient());
        viewModel.LedgerBookIdText = "8b8cacd6-f013-40bb-912e-fc250b8d7691";
        viewModel.DimensionOverridesText = "BookId=44444444-4444-4444-4444-444444444444";

        var built = viewModel.TryBuildRunRequest(out var request, out var error);

        built.Should().BeFalse();
        request.Should().BeNull();
        error.Should().Contain("must match the explicit ledger book id");
    }

    [Fact]
    public void RunRequest_UnknownDimensionOverride_IsRejectedInsteadOfSilentlyWideningScope()
    {
        var viewModel = CreateConfiguredViewModel(new FakeReportingGovernanceApiClient());
        viewModel.DimensionOverridesText = "StrategyId=strategy-1;StratgeyId=typo-would-be-dropped";

        var built = viewModel.TryBuildRunRequest(out var request, out var error);

        built.Should().BeFalse();
        request.Should().BeNull();
        error.Should().Contain("Unsupported dimension override").And.Contain("StratgeyId");
    }

    [Theory]
    [InlineData(ReportingEntityScopeKindDto.Entity, "The scoped entity id is required.")]
    [InlineData(ReportingEntityScopeKindDto.Portfolio, "The scoped portfolio id is required.")]
    [InlineData(ReportingEntityScopeKindDto.Investor, "The scoped investor id is required.")]
    public void RunRequest_MissingSelectedScopeIdentifier_IsRejectedLocally(
        ReportingEntityScopeKindDto scopeKind,
        string expectedError)
    {
        var viewModel = CreateConfiguredViewModel(new FakeReportingGovernanceApiClient());
        viewModel.EntityScopeKind = scopeKind;
        viewModel.EntityId = string.Empty;
        viewModel.PortfolioId = string.Empty;
        viewModel.InvestorId = string.Empty;

        var built = viewModel.TryBuildRunRequest(out var request, out var error);

        built.Should().BeFalse();
        request.Should().BeNull();
        error.Should().Be(expectedError);
    }

    [Fact]
    public async Task BlockedReadiness_DisablesGenerationAndSurfacesServerReasons()
    {
        var client = new FakeReportingGovernanceApiClient
        {
            CanGenerateDraft = false,
            CanGenerateFinal = false,
            BlockingReasons = ["Reconciliation checkpoint is incomplete.", "Evidence appendix is missing."]
        };
        var viewModel = CreateConfiguredViewModel(client);

        await viewModel.AssessReadinessCommand.ExecuteAsync(null);

        viewModel.GenerateGovernedRunCommand.CanExecute(null).Should().BeFalse();
        viewModel.ReadinessStatusText.Should().Contain("blocked");
        viewModel.ReadinessBlockerText.Should().Contain("Reconciliation checkpoint");
        viewModel.GenerateRunTooltip.Should().Contain("Evidence appendix");
        client.RunCalls.Should().Be(0);
    }

    [Fact]
    public async Task ParameterChange_InvalidatesPreviouslyReadyReceiptBeforeGeneration()
    {
        var client = new FakeReportingGovernanceApiClient();
        var viewModel = CreateConfiguredViewModel(client);
        await viewModel.AssessReadinessCommand.ExecuteAsync(null);
        viewModel.GenerateGovernedRunCommand.CanExecute(null).Should().BeTrue();

        viewModel.PeriodId = "2026-07";

        viewModel.Readiness.Should().BeNull();
        viewModel.GenerateGovernedRunCommand.CanExecute(null).Should().BeFalse();
        viewModel.GenerateRunTooltip.Should().Contain("Assess server readiness");
    }

    [Fact]
    public async Task GenerateGovernedRun_ExecutesCertifiedRunThenAttachesCanonicalDraft()
    {
        var client = new FakeReportingGovernanceApiClient();
        var viewModel = CreateConfiguredViewModel(client);
        await viewModel.AssessReadinessCommand.ExecuteAsync(null);

        await viewModel.GenerateGovernedRunCommand.ExecuteAsync(null);

        client.RunCalls.Should().Be(1);
        viewModel.CurrentRunId.Should().Be("run-42");
        viewModel.CurrentRun.Should().NotBeNull();
        viewModel.CurrentRun!.GovernanceState.Should().Be("Draft");
        viewModel.ValidateCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task LifecycleCommands_AdvanceOnlyThroughServerAdvertisedActionsAndProjectMakerCheckerEvidence()
    {
        var client = new FakeReportingGovernanceApiClient
        {
            GovernedRun = BuildRun("Draft", version: 1)
        };
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = "run-42";

        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);
        viewModel.ValidateCommand.CanExecute(null).Should().BeTrue();
        viewModel.SubmitCommand.CanExecute(null).Should().BeFalse();

        await viewModel.ValidateCommand.ExecuteAsync(null);
        viewModel.CurrentRun!.GovernanceState.Should().Be("Validated");
        viewModel.SubmitCommand.CanExecute(null).Should().BeTrue();

        await viewModel.SubmitCommand.ExecuteAsync(null);
        viewModel.CurrentRun!.GovernanceState.Should().Be("InReview");
        viewModel.ApproveCommand.CanExecute(null).Should().BeFalse();

        viewModel.ApprovalDecisionNote = "Independent tie-out reviewed against retained evidence.";
        viewModel.ApproveCommand.CanExecute(null).Should().BeTrue();
        await viewModel.ApproveCommand.ExecuteAsync(null);
        viewModel.CurrentRun!.GovernanceState.Should().Be("Approved");
        viewModel.MakerCheckerStatusText.Should().Contain("maker@example.test").And.Contain("checker@example.test")
            .And.Contain("approved against review").And.Contain("of version 3").And.Contain("WithinTolerance");

        await viewModel.ReleaseCommand.ExecuteAsync(null);
        viewModel.CurrentRun!.GovernanceState.Should().Be("Released");
        viewModel.ArtifactSummaryText.Should().Contain("2 immutable artifact(s)");
        viewModel.ReleasedArtifacts.Select(static artifact => artifact.ArtifactId)
            .Should().Equal("artifact-pdf", "artifact-manifest");
        viewModel.CertifiedSnapshotText.Should().Contain("snapshot-42");
        viewModel.ScopeSnapshotText.Should().Contain("tenant-a").And.Contain("fund-atlas");
        client.TransitionCalls.Should().Equal("validate:1", "submit:2", "approve:3", "release:4");
    }

    [Fact]
    public async Task LoadedGovernedRun_ProjectsRetainedReadinessSeparatelyFromPreflightEvidence()
    {
        var client = new FakeReportingGovernanceApiClient
        {
            GovernedRun = BuildRun("Draft", version: 1)
        };
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = "run-42";

        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);

        viewModel.Readiness.Should().BeNull("no preflight assessment was performed in this desktop session");
        viewModel.RetainedReadiness.Should().NotBeNull();
        viewModel.RetainedReadinessStatusText.Should().StartWith("Ready");
        viewModel.RetainedReadinessReceiptText.Should().Contain("receipt-42").And.Contain(new string('f', 64));
        viewModel.RetainedReadinessChecks.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new ReportingGovernedReadinessCheckRow(
                "reconciliation",
                "Passed",
                "No failure reason retained.",
                "reconciliation-evidence-42"));
    }

    [Fact]
    public async Task LoadedGovernedRun_ProjectsExactNormalizedParametersAndTypedAccessPolicy()
    {
        var client = new FakeReportingGovernanceApiClient
        {
            GovernedRun = BuildRun("Draft", version: 1)
        };
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = "run-42";

        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);

        viewModel.RetainedParameterRows.Should().Contain(row =>
            row.Group == "Period" && row.Name == "As-of date" && row.Value == "2026-06-30");
        viewModel.RetainedParameterRows.Should().Contain(row =>
            row.Group == "Dimension" && row.Name == "Strategy" && row.Value == "strategy-42");
        viewModel.RetainedParameterRows.Should().Contain(row =>
            row.Group == "Template parameter" && row.Name == "audience" && row.Value == "board");
        viewModel.RetainedParameterStatusText.Should().Contain(new string('1', 64));
        viewModel.RetainedAccessOwnerText.Should().Contain("maker@example.test").And.Contain("owner access disabled");
        viewModel.RetainedAccessPolicyText.Should().Contain("board-access/7").And.Contain(new string('a', 64));
        viewModel.RetainedAccessPrincipals.Should().BeEquivalentTo(
        [
            new ReportingGovernanceAccessPrincipalDto("User", "maker@example.test"),
            new ReportingGovernanceAccessPrincipalDto("Group", "board-reviewers"),
            new ReportingGovernanceAccessPrincipalDto("Company", "company-a")
        ], options => options.WithStrictOrdering());
    }

    [Fact]
    public async Task LifecycleCommands_FailClosedWithoutActionAvailabilityEvenWhenStateLabelLooksEligible()
    {
        var client = new FakeReportingGovernanceApiClient
        {
            GovernedRun = BuildRun("Draft", version: 8, actionAvailability: [])
        };
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = "run-42";

        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);

        viewModel.ValidateCommand.CanExecute(null).Should().BeFalse();
        viewModel.ValidateTooltip.Should().Contain("did not advertise ValidateRun");
        client.TransitionCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task LifecycleCommand_UsesMatchingServerAdvertisedExpectedVersion()
    {
        var client = new FakeReportingGovernanceApiClient
        {
            GovernedRun = BuildRun(
                "Released",
                version: 41,
                includeRelease: true,
                actionAvailability:
                [
                    new ReportingGovernanceActionAvailabilityDto(
                        "ValidateRun",
                        IsAllowed: true,
                        BlockedReason: null,
                        ExpectedVersion: 41)
                ])
        };
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = "run-42";

        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);
        viewModel.ValidateCommand.CanExecute(null).Should().BeTrue();
        await viewModel.ValidateCommand.ExecuteAsync(null);

        client.TransitionCalls.Should().ContainSingle().Which.Should().Be("validate:41");
    }

    [Fact]
    public async Task LifecycleCommand_StaleServerActionProjectionFailsClosedUntilRefresh()
    {
        var client = new FakeReportingGovernanceApiClient
        {
            GovernedRun = BuildRun(
                "Draft",
                version: 90,
                actionAvailability:
                [
                    new ReportingGovernanceActionAvailabilityDto(
                        "ValidateRun",
                        IsAllowed: true,
                        BlockedReason: null,
                        ExpectedVersion: 41)
                ])
        };
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = "run-42";

        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);

        viewModel.ValidateCommand.CanExecute(null).Should().BeFalse();
        viewModel.ValidateTooltip.Should().Contain("targets retained version 41")
            .And.Contain("loaded run is version 90")
            .And.Contain("Refresh");
        client.TransitionCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task RestatementApproval_ActivatesNewDraftRevisionWithoutMutatingReleasedRun()
    {
        var released = BuildRun("Released", version: 5, revision: 1, includeRelease: true);
        var client = new FakeReportingGovernanceApiClient { GovernedRun = released };
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = released.RunId;
        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);

        viewModel.RestatementReason = "Late administrator adjustment with retained journal evidence.";
        await viewModel.RequestRestatementCommand.ExecuteAsync(null);

        viewModel.CurrentRestatement.Should().NotBeNull();
        viewModel.CurrentRun.Should().BeSameAs(released);
        viewModel.ApproveRestatementCommand.CanExecute(null).Should().BeTrue();

        await viewModel.ApproveRestatementCommand.ExecuteAsync(null);

        viewModel.CurrentRun!.RunId.Should().Be("run-42-r2");
        viewModel.CurrentRun.Revision.Should().Be(2);
        viewModel.CurrentRun.GovernanceState.Should().Be("Draft");
        viewModel.CurrentRun.RestatementOfRunId.Should().Be("run-42");
        viewModel.RestatementStatusText.Should().Contain("governed revision");
        client.RestatementApprovalExpectedVersion.Should().Be(1);
    }

    [Fact]
    public async Task SecureDistribution_RequiresServerReleaseReceiptAndQueuesOnlyReleasedArtifactIds()
    {
        var client = new FakeReportingGovernanceApiClient
        {
            GovernedRun = BuildRun("Approved", version: 4)
        };
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = "run-42";
        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);

        viewModel.QueueDeliveryCommand.CanExecute(null).Should().BeFalse();
        viewModel.QueueDeliveryTooltip.Should().Contain("release receipt");

        await viewModel.ReleaseCommand.ExecuteAsync(null);
        viewModel.DistributionId = "distribution-board-july";
        viewModel.TransportId = "secure-portal";
        viewModel.RecipientPrincipalId = "board-reviewers";
        viewModel.Destination = "secure-portal";
        viewModel.DeliverySubject = "July board pack";
        viewModel.DeliveryBody = "Use the secure portal to review the released board pack.";
        await viewModel.QueueDeliveryCommand.ExecuteAsync(null);

        client.LastDeliveryRequest.Should().NotBeNull();
        var request = client.LastDeliveryRequest!;
        request.RunId.Should().Be("run-42");
        request.ArtifactIds.Should().Equal("artifact-pdf", "artifact-manifest");
        request.RecipientPrincipalId.Should().Be("board-reviewers");
        request.GrantLifetimeSeconds.Should().Be(1800);
        request.GrantMaxUses.Should().Be(1);
        viewModel.DistributionStatusText.Should().Contain("Queued").And.Contain("delivery-job-1");
        viewModel.DeliveryHistory.Should().ContainSingle(delivery => delivery.JobId == "delivery-job-1");
    }

    [Fact]
    public async Task SecureDistribution_UsesOnlyServerAdvertisedTransportAndExplicitCallerCapabilities()
    {
        var client = new FakeReportingGovernanceApiClient
        {
            GovernedRun = BuildRun("Released", version: 5, includeRelease: true),
            DistributionCapabilities = BuildDistributionCapabilities(
                canQueue: true,
                canIssue: false,
                canRevoke: true,
                transportId: "managed-recipient-relay",
                requiresDestination: true)
        };
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = "run-42";

        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);

        viewModel.TransportOptions.Select(static transport => transport.TransportId)
            .Should().Equal("managed-recipient-relay");
        viewModel.TransportId.Should().Be("managed-recipient-relay");
        viewModel.CanIssueAccessGrant.Should().BeFalse();
        viewModel.CanRevokeAccessGrant.Should().BeTrue();
        viewModel.QueueDeliveryCommand.CanExecute(null).Should().BeFalse();
        viewModel.QueueDeliveryTooltip.Should().Contain("Destination is required");

        viewModel.Destination = "recipient@example.test";
        await viewModel.QueueDeliveryCommand.ExecuteAsync(null);

        client.LastDeliveryRequest.Should().NotBeNull();
        client.LastDeliveryRequest!.TransportId.Should().Be("managed-recipient-relay");
    }

    [Fact]
    public async Task SecureDistribution_ResolverBackedExternalTransportQueuesWithBlankDestinationAssertion()
    {
        var client = new FakeReportingGovernanceApiClient
        {
            GovernedRun = BuildRun("Released", version: 5, includeRelease: true),
            DistributionCapabilities = BuildDistributionCapabilities(
                canQueue: true,
                canIssue: true,
                canRevoke: true,
                transportId: "managed-recipient-relay",
                requiresDestination: false,
                isExternal: true)
        };
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = "run-42";

        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);

        viewModel.Destination.Should().BeEmpty();
        viewModel.DestinationFieldLabel.Should().Be("Destination assertion (optional)");
        viewModel.DestinationFieldHelp.Should().Contain("server resolves");
        viewModel.QueueDeliveryCommand.CanExecute(null).Should().BeTrue();

        await viewModel.QueueDeliveryCommand.ExecuteAsync(null);

        client.LastDeliveryRequest.Should().NotBeNull();
        client.LastDeliveryRequest!.TransportId.Should().Be("managed-recipient-relay");
        client.LastDeliveryRequest.Destination.Should().BeEmpty();
    }

    [Fact]
    public async Task SecureDistribution_FailsClosedWhenServerDeniesQueueEvenForReleasedRun()
    {
        var client = new FakeReportingGovernanceApiClient
        {
            GovernedRun = BuildRun("Released", version: 5, includeRelease: true),
            DistributionCapabilities = BuildDistributionCapabilities(
                canQueue: false,
                canIssue: false,
                canRevoke: false,
                transportId: "secure-managed-portal",
                requiresDestination: false,
                actionDisabledReasonCode: "DELIVER_PERMISSION_REQUIRED")
        };
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = "run-42";

        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);

        viewModel.QueueDeliveryCommand.CanExecute(null).Should().BeFalse();
        viewModel.QueueDeliveryTooltip.Should().Be("DELIVER_PERMISSION_REQUIRED");
        viewModel.IssueAccessGrantCommand.CanExecute(null).Should().BeFalse();
        viewModel.IssueAccessGrantTooltip.Should().Be("DELIVER_PERMISSION_REQUIRED");
        viewModel.RevokeAccessGrantCommand.CanExecute(null).Should().BeFalse();
        viewModel.DistributionCapabilityStatusText.Should().Contain("queue blocked")
            .And.Contain("issue grant blocked")
            .And.Contain("revoke grant blocked");
        client.LastDeliveryRequest.Should().BeNull();
    }

    [Fact]
    public async Task AccessGrantIssueAndRevoke_UseServerCapabilitiesAndRefreshNonSecretState()
    {
        var client = new FakeReportingGovernanceApiClient
        {
            GovernedRun = BuildRun("Released", version: 5, includeRelease: true)
        };
        client.AccessGrantHistory.Add(new SecureReportingAccessGrantSummaryResponse(
            "grant-expired",
            "run-42",
            "package-run-42-v1",
            "former-reviewer",
            false,
            ["artifact-pdf"],
            "Expired",
            DateTimeOffset.Parse("2026-07-01T08:00:00Z"),
            DateTimeOffset.Parse("2026-07-01T08:30:00Z"),
            MaxUses: 1,
            UseCount: 0,
            LastUsedAtUtc: null,
            RevokedAtUtc: null,
            RevokedBy: null,
            RevocationReason: null));
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = "run-42";
        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);

        viewModel.AccessGrants.Should().ContainSingle(grant => grant.State == "Expired");
        viewModel.IssueAccessGrantCommand.CanExecute(null).Should().BeTrue();
        viewModel.RecipientPrincipalId = "current-reviewers";
        await viewModel.IssueAccessGrantCommand.ExecuteAsync(null);

        viewModel.LastIssuedRecipientAccessUri.Should().StartWith("/")
            .And.Contain("#token=")
            .And.NotContain("?token=");
        viewModel.AccessGrants.Should().Contain(grant =>
            grant.GrantId == "grant-issued" && grant.State == "Active");
        client.LastGrantIssueRequest.Should().NotBeNull();
        client.LastGrantIssueRequest!.ArtifactIds.Should().Equal("artifact-pdf", "artifact-manifest");

        viewModel.SelectedAccessGrantId = "grant-issued";
        viewModel.GrantRevocationReason = "Recipient engagement ended.";
        viewModel.RevokeAccessGrantCommand.CanExecute(null).Should().BeTrue();
        await viewModel.RevokeAccessGrantCommand.ExecuteAsync(null);

        viewModel.HasLastIssuedRecipientAccessUri.Should().BeFalse();
        viewModel.SelectedAccessGrant.Should().NotBeNull();
        viewModel.SelectedAccessGrant!.State.Should().Be("Revoked");
        viewModel.SelectedAccessGrant.RevokedAtUtc.Should().NotBeNull();
        viewModel.SelectedAccessGrant.RevocationReason.Should().Be("Recipient engagement ended.");
        viewModel.RevokeAccessGrantCommand.CanExecute(null).Should().BeFalse();
        client.LastRevokedGrantId.Should().Be("grant-issued");
        client.LastRevocationReason.Should().Be("Recipient engagement ended.");
    }

    [Fact]
    public async Task AccessGrantIssue_RejectsQueryTokenRecipientLinkWithoutDisplayingBearer()
    {
        var client = new FakeReportingGovernanceApiClient
        {
            GovernedRun = BuildRun("Released", version: 5, includeRelease: true),
            GrantIssueRecipientAccessUri =
                "/portal/reporting/access-grants/grant-issued/exchange?token=query-secret#artifact=artifact-pdf"
        };
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = "run-42";
        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);

        await viewModel.IssueAccessGrantCommand.ExecuteAsync(null);

        viewModel.HasError.Should().BeTrue();
        viewModel.ErrorText.Should().Contain("unsafe recipient link");
        viewModel.ErrorText.Should().NotContain("query-secret");
        viewModel.LastIssuedRecipientAccessUri.Should().BeEmpty();
        viewModel.HasLastIssuedRecipientAccessUri.Should().BeFalse();
    }

    [Theory]
    [InlineData("//attacker.example/exchange#token=opaque")]
    [InlineData("/\\attacker.example/exchange#token=opaque")]
    [InlineData("/portal/reporting/access-grants/grant-issued/exchange#token=opaque&artifact=artifact-pdf")]
    [InlineData("/portal/reporting/access-grants/grant-issued/exchange\n#token=opaque")]
    public async Task AccessGrantIssue_RejectsNonLocalOrAmbiguousFragmentWithoutDisplayingBearer(
        string unsafeRecipientAccessUri)
    {
        var client = new FakeReportingGovernanceApiClient
        {
            GovernedRun = BuildRun("Released", version: 5, includeRelease: true),
            GrantIssueRecipientAccessUri = unsafeRecipientAccessUri
        };
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = "run-42";
        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);

        await viewModel.IssueAccessGrantCommand.ExecuteAsync(null);

        viewModel.HasError.Should().BeTrue();
        viewModel.ErrorText.Should().Contain("unsafe recipient link");
        viewModel.ErrorText.Should().NotContain("opaque");
        viewModel.LastIssuedRecipientAccessUri.Should().BeEmpty();
        viewModel.HasLastIssuedRecipientAccessUri.Should().BeFalse();
    }

    [Fact]
    public async Task DistributionCatalogFailure_LeavesQueueFailClosedAndRefreshSupportsRecovery()
    {
        var client = new FakeReportingGovernanceApiClient
        {
            GovernedRun = BuildRun("Released", version: 5, includeRelease: true),
            DistributionCapabilitiesFailure =
                ApiResponse<SecureReportingDistributionCapabilityCatalog>.Fail("catalog unavailable", 503)
        };
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = "run-42";

        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);

        viewModel.CurrentRun.Should().NotBeNull();
        viewModel.HasDistributionCapabilities.Should().BeFalse();
        viewModel.QueueDeliveryCommand.CanExecute(null).Should().BeFalse();
        viewModel.ErrorText.Should().Contain("catalog unavailable");

        client.DistributionCapabilitiesFailure = null;
        await viewModel.RefreshDistributionCapabilitiesCommand.ExecuteAsync(null);

        viewModel.HasError.Should().BeFalse();
        viewModel.HasDistributionCapabilities.Should().BeTrue();
        viewModel.TransportOptions.Should().NotBeEmpty();
    }

    [Fact]
    public async Task ChangingRunScope_ClearsRecipientAndCallerCapabilityStateBeforeReload()
    {
        var client = new FakeReportingGovernanceApiClient
        {
            GovernedRun = BuildRun("Released", version: 5, includeRelease: true)
        };
        var viewModel = CreateConfiguredViewModel(client);
        viewModel.CurrentRunId = "run-42";
        await viewModel.LoadGovernedRunCommand.ExecuteAsync(null);
        viewModel.RecipientPrincipalId = "tenant-a-reviewers";
        viewModel.Destination = "tenant-a@example.test";

        viewModel.CurrentRunId = "run-from-another-scope";

        viewModel.CurrentRun.Should().BeNull();
        viewModel.RecipientPrincipalId.Should().BeEmpty();
        viewModel.Destination.Should().BeEmpty();
        viewModel.DistributionCapabilities.Should().BeNull();
        viewModel.TransportOptions.Should().BeEmpty();
        viewModel.QueueDeliveryCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public void ApplyScheduleRecords_ProjectsAccessPolicyHashAndTokenFreeReleaseHandoffState()
    {
        var viewModel = CreateConfiguredViewModel(new FakeReportingGovernanceApiClient());
        var policyHash = new string('7', 64);
        viewModel.ApplyScheduleRecords(
        [
            new ReportingScheduleRecordDto(
                "schedule-board",
                "board-governance-packet",
                "0 8 1 * *",
                new DateOnly(2026, 6, 30),
                DateTimeOffset.Parse("2026-07-01T08:00:00Z"),
                3,
                "maker@example.test",
                ReportingScheduleStateDto.Active,
                DateTimeOffset.Parse("2026-06-01T08:00:00Z"),
                DateTimeOffset.Parse("2026-07-01T08:05:00Z"),
                LastRunId: "run-42",
                ReleaseDeliveryHandoffs:
                [
                    new ReportingScheduledReleaseHandoffDto(
                        HandoffId: "handoff-42",
                        TenantId: "tenant-a",
                        CompanyId: "company-a",
                        ScheduleId: "schedule-board",
                        RunId: "run-42",
                        TemplateId: "board-governance-packet",
                        DistributionId: "distribution-board",
                        TargetDistributionId: "distribution-board",
                        TransportId: "managed-relay",
                        RecipientPrincipalId: "board-reviewers",
                        Destination: "server-resolved@example.test",
                        Subject: "Board packet",
                        Body: "Use the governed portal.",
                        RequestedFormats: [GovernanceReportArtifactFormatDto.Pdf],
                        ArtifactIds: ["artifact-pdf"],
                        GrantLifetimeSeconds: 1800,
                        GrantMaxUses: 1,
                        MaxAttempts: 3,
                        CreatedAtUtc: DateTimeOffset.Parse("2026-07-01T08:06:00Z"),
                        State: ReportingScheduledReleaseHandoffStateDto.Enqueued,
                        EnqueuedDeliveryJobId: "delivery-job-42",
                        EnqueuedAtUtc: DateTimeOffset.Parse("2026-07-01T08:07:00Z"),
                        RecipientPrincipalKind: "Group")
                ],
                AccessPolicySnapshotHash: policyHash),
            new ReportingScheduleRecordDto(
                "schedule-investor",
                "investor-monthly-statement",
                "0 8 1 * *",
                new DateOnly(2026, 6, 30),
                DateTimeOffset.Parse("2026-07-01T08:00:00Z"),
                3,
                "maker@example.test",
                ReportingScheduleStateDto.Active,
                DateTimeOffset.Parse("2026-06-01T08:00:00Z"),
                DateTimeOffset.Parse("2026-07-01T08:05:00Z"),
                AccessPolicySnapshotHash: new string('8', 64))
        ]);

        viewModel.ScheduleReleaseHandoffs.Should().HaveCount(2);
        viewModel.ScheduleReleaseHandoffs.Should().ContainEquivalentOf(new
        {
            ScheduleId = "schedule-board",
            AccessPolicySnapshotHash = policyHash,
            HandoffId = "handoff-42",
            RunId = "run-42",
            State = "Enqueued",
            Recipient = "Group:board-reviewers",
            TransportId = "managed-relay",
            DeliveryJobId = "delivery-job-42"
        });
        viewModel.ScheduleReleaseHandoffs.Should().Contain(row =>
            row.ScheduleId == "schedule-investor"
            && row.HandoffId == "No retained handoff"
            && row.AccessPolicySnapshotHash == new string('8', 64));
        viewModel.ScheduleReleaseHandoffs.SelectMany(static row => new[]
            { row.HandoffId, row.RunId, row.State, row.Recipient, row.TransportId, row.DeliveryJobId })
            .Should().NotContain(value => value.Contains("token", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task FailedReadiness_ClearsBusyStateAndSupportsRecovery()
    {
        var client = new FakeReportingGovernanceApiClient
        {
            ReadinessFailure = ApiResponse<ReportingRunReadinessDto>.Fail("service unavailable", 503)
        };
        var viewModel = CreateConfiguredViewModel(client);

        await viewModel.AssessReadinessCommand.ExecuteAsync(null);

        viewModel.IsBusy.Should().BeFalse();
        viewModel.HasError.Should().BeTrue();
        viewModel.ErrorText.Should().Contain("service unavailable");

        client.ReadinessFailure = null;
        await viewModel.AssessReadinessCommand.ExecuteAsync(null);
        viewModel.HasError.Should().BeFalse();
        viewModel.Readiness.Should().NotBeNull();
    }

    private static ReportingGovernanceWorkbenchViewModel CreateConfiguredViewModel(
        FakeReportingGovernanceApiClient client)
    {
        var viewModel = new ReportingGovernanceWorkbenchViewModel(client);
        viewModel.SetFundContext("fund-atlas", "USD");
        viewModel.PeriodId = "2026-06";
        viewModel.AsOfDateText = "2026-06-30";
        viewModel.LedgerBookCode = "primary";
        return viewModel;
    }

    private static ReportingRunReview BuildReview(
        string runId,
        long version,
        string snapshotHash,
        string reviewId) =>
        new(
            reviewId,
            runId,
            version,
            snapshotHash,
            "2026-06",
            "USD",
            "GAAP",
            "prior-run",
            2,
            [new ReportingReviewChange("commissionRate", "0.001", "0.0015")],
            [new ReportingReviewChange("income/dividend-row", "source-revision-1", "source-revision-2")],
            [new ReportingReviewLine(
                "income",
                "dividend-income",
                "amount",
                "Changed",
                "100.00",
                "105.00",
                "5.00",
                "5.00",
                ["prior-snapshot", "current-snapshot"])
            {
                IsMeasure = true,
                MaterialityOutcome = "WithinTolerance"
            }],
            "WithinTolerance",
            0,
            []);

    private static GovernedReportingRunDto BuildRun(
        string state,
        long version,
        int revision = 1,
        bool includeRelease = false,
        string runId = "run-42",
        string? restatementOfRunId = null,
        IReadOnlyList<ReportingGovernanceActionAvailabilityDto>? actionAvailability = null,
        ReportingGovernanceReviewEvidenceDto? reviewEvidence = null)
    {
        var maker = Authority("maker@example.test", "CreateRun", "ExecuteRun", "ValidateRun", "SubmitRun", "RequestRestatement");
        var checker = Authority("checker@example.test", "ApproveRun", "ApproveRestatement", "ReleaseRun");
        var approval = state is "Approved" or "Released"
            ? new ReportingGovernanceApprovalDto(checker, DateTimeOffset.Parse("2026-07-01T12:00:00Z"), "Independent review complete.")
            { ReviewEvidence = reviewEvidence }
            : null;
        var release = includeRelease || state == "Released"
            ? new ReportingGovernanceReleaseDto(
                checker,
                DateTimeOffset.Parse("2026-07-01T13:00:00Z"),
                "manifest-42",
                new string('b', 64),
                [
                    new ReportingGovernanceArtifactDto("artifact-pdf", new string('c', 64), 1_024),
                    new ReportingGovernanceArtifactDto("artifact-manifest", new string('d', 64), 512)
                ],
                ["evidence-release-1"])
            : null;

        return new GovernedReportingRunDto(
            runId,
            "series-42",
            revision,
            "board-governance-packet",
            "1",
            new ReportingGovernanceOperationalScopeDto(
                "tenant-a",
                "organization-a",
                "company-a",
                "fund-atlas",
                "primary",
                "2026-06"),
            new ReportingGovernanceAccessScopeDto(
                "board-access",
                "7",
                "PrincipalScoped",
                "maker@example.test",
                AllowOwnerAccess: false,
                Principals:
                [
                    new ReportingGovernanceAccessPrincipalDto("User", "maker@example.test"),
                    new ReportingGovernanceAccessPrincipalDto("Group", "board-reviewers"),
                    new ReportingGovernanceAccessPrincipalDto("Company", "company-a")
                ],
                PolicyHash: new string('a', 64)),
            new ReportingGovernanceCertifiedSnapshotDto(
                "snapshot-42",
                new string('e', 64),
                "recon-42",
                DateTimeOffset.Parse("2026-06-30T23:59:59Z"),
                ParametersHash: new string('1', 64)),
            maker,
            DateTimeOffset.Parse("2026-07-01T10:00:00Z"),
            restatementOfRunId,
            "Succeeded",
            state,
            version,
            new ReportingGovernanceReadinessDto(
                "receipt-42",
                new string('f', 64),
                DateTimeOffset.Parse("2026-07-01T10:05:00Z"),
                IsReady: true,
                Checks:
                [
                    new ReportingGovernanceReadinessCheckDto(
                        "reconciliation",
                        Passed: true,
                        EvidenceIds: ["reconciliation-evidence-42"],
                        FailureReason: null)
                ]),
            approval,
            release,
            [],
            NormalizedParameters: new ReportingRunParametersDto(
                new ReportingRunScopeDto(
                    "fund-atlas",
                    ReportingEntityScopeKindDto.Portfolio,
                    EntityId: "entity-42",
                    PortfolioId: "portfolio-42",
                    Dimensions: new LedgerDimensionSetDto(
                        FundId: "fund-atlas",
                        EntityId: "entity-42",
                        StrategyId: "strategy-42",
                        OrganizationId: "organization-a",
                        PortfolioId: "portfolio-42",
                        BookId: "primary")),
                "2026-06",
                new DateOnly(2026, 6, 30),
                new ReportingLedgerBookSelectionDto(LedgerBookCode: "primary"),
                ReportingAccountingBasisDto.Gaap,
                "USD",
                ReportingConsolidationLevelDto.Portfolio,
                ReportingOutputFormatDto.Pdf,
                ReportingFinalityDto.Final,
                IncludeSupportingSchedules: true,
                IncludeEvidenceAppendix: true,
                TemplateParameters: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["audience"] = "board"
                }),
            ActionAvailability: actionAvailability ?? BuildRunActionAvailability(state, version));
    }

    private static IReadOnlyList<ReportingGovernanceActionAvailabilityDto> BuildRunActionAvailability(
        string state,
        long version) =>
    [
        Action("ValidateRun", state == "Draft", version),
        Action("SubmitRun", state == "Validated", version),
        Action("ApproveRun", state == "InReview", version),
        Action("ReleaseRun", state == "Approved", version),
        Action("RequestRestatement", state == "Released", version)
    ];

    private static ReportingGovernanceActionAvailabilityDto Action(
        string action,
        bool allowed,
        long expectedVersion) =>
        new(
            action,
            allowed,
            allowed ? null : $"Server blocked {action} for this caller.",
            expectedVersion);

    private static SecureReportingDistributionCapabilityCatalog BuildDistributionCapabilities(
        bool canQueue = true,
        bool canIssue = true,
        bool canRevoke = true,
        string transportId = "secure-portal",
        bool requiresDestination = false,
        bool? isExternal = null,
        string? actionDisabledReasonCode = null) =>
        new(
            canQueue,
            canIssue,
            canRevoke,
            actionDisabledReasonCode,
            [
                new SecureReportingTransportCapability(
                    transportId,
                    "Managed reporting transport",
                    (isExternal ?? requiresDestination) ? "ExternalNotification" : "SecurePortal",
                    IsExternal: isExternal ?? requiresDestination,
                    RequiresDestination: requiresDestination,
                    UsesGovernedRecipientScope: true,
                    IssuesAccessGrant: isExternal ?? requiresDestination,
                    SupportsProviderReceipts: isExternal ?? requiresDestination,
                    IsConfigured: true,
                    IsInfrastructureReady: true,
                    InfrastructureDisabledReasonCode: null,
                    IsReady: canQueue,
                    DisabledReasonCode: canQueue ? null : actionDisabledReasonCode)
            ]);

    private static ReportingGovernanceAuthorityDto Authority(string actor, params string[] permissions) =>
        new(
            actor,
            "tenant-a",
            "organization-a",
            "company-a",
            permissions,
            "HumanOperator",
            "correlation-42",
            [actor]);

    [Fact]
    public async Task LateGovernedRunRead_CannotRestoreAnEarlierRunAfterSelectionRoundTrip()
    {
        var pending = new TaskCompletionSource<ApiResponse<GovernedReportingRunDto>>();
        var client = new FakeReportingGovernanceApiClient { PendingGovernedRead = pending.Task };
        var model = CreateConfiguredViewModel(client);
        model.CurrentRunId = "run-42";
        var read = model.LoadGovernedRunCommand.ExecuteAsync(null);
        model.CurrentRunId = "other-run";
        model.CurrentRunId = "run-42";
        pending.SetResult(ApiResponse<GovernedReportingRunDto>.Ok(BuildRun("Draft", 1)));
        await read;
        model.CurrentRun.Should().BeNull();
        model.RetainedAmounts.Rows.Should().BeEmpty();
        model.RetainedAmounts.ProofDrawer.IsOpen.Should().BeFalse();
    }

    [Fact]
    public async Task GovernedRunRead_ForeignResponseCannotBecomeTheSelectedReport()
    {
        var client = new FakeReportingGovernanceApiClient { GovernedRun = BuildRun("Draft", 1, runId: "foreign-run") };
        var model = CreateConfiguredViewModel(client);
        model.CurrentRunId = "run-42";
        await model.LoadGovernedRunCommand.ExecuteAsync(null);
        model.CurrentRun.Should().BeNull();
        model.ErrorText.Should().Contain("does not match the selected run");
    }

    [Theory]
    [InlineData("Approve", "InReview")]
    [InlineData("Validate", "Draft")]
    [InlineData("Submit", "Validated")]
    [InlineData("Release", "Approved")]
    public async Task LateLifecycleResponse_PreservesServerOutcomeWithoutRestoringOldRun(string action, string state)
    {
        var pause = new TaskCompletionSource<bool>();
        var client = new FakeReportingGovernanceApiClient { GovernedRun = BuildRun(state, 1) };
        var model = CreateConfiguredViewModel(client);
        model.CurrentRunId = "run-42";
        await model.LoadGovernedRunCommand.ExecuteAsync(null);
        model.ApprovalDecisionNote = "Independent retained review.";
        client.PauseResponses = pause.Task;
        var command = action switch
        {
            "Approve" => model.ApproveCommand,
            "Validate" => model.ValidateCommand,
            "Submit" => model.SubmitCommand,
            _ => model.ReleaseCommand
        };
        var response = command.ExecuteAsync(null);
        model.CurrentRunId = "newly-selected-run";
        pause.SetResult(true);
        await response;
        client.TransitionCalls.Should().ContainSingle();
        client.GovernedRun.Version.Should().Be(2, "the server-side action already completed");
        model.CurrentRunId.Should().Be("newly-selected-run");
        model.CurrentRun.Should().BeNull();
        model.RetainedAmounts.Rows.Should().BeEmpty();
        model.RetainedAmounts.ProofDrawer.IsOpen.Should().BeFalse();
        model.ValidateCommand.CanExecute(null).Should().BeFalse();
        model.StatusText.Should().Contain("retained history");
    }

    [Fact]
    public async Task LateGenerationResponse_DoesNotAttachOrSelectRunAfterUserSelectionChanged()
    {
        var client = new FakeReportingGovernanceApiClient();
        var model = CreateConfiguredViewModel(client);
        await model.AssessReadinessCommand.ExecuteAsync(null);
        var pause = new TaskCompletionSource<bool>();
        client.PauseResponses = pause.Task;
        var generated = model.GenerateGovernedRunCommand.ExecuteAsync(null);
        model.CurrentRunId = "newly-selected-run";
        pause.SetResult(true);
        await generated;
        client.RunCalls.Should().Be(1);
        client.GovernCalls.Should().Be(0);
        model.CurrentRunId.Should().Be("newly-selected-run");
        model.CurrentRun.Should().BeNull();
        model.RetainedAmounts.Rows.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateRestatementResponse_CannotRestoreOldScopeOrSelectItsNewRevision(bool approve)
    {
        var client = new FakeReportingGovernanceApiClient { GovernedRun = BuildRun("Released", 5, includeRelease: true) };
        var model = CreateConfiguredViewModel(client);
        model.CurrentRunId = "run-42";
        await model.LoadGovernedRunCommand.ExecuteAsync(null);
        model.RestatementReason = "Retained source adjustment.";
        if (approve)
            await model.RequestRestatementCommand.ExecuteAsync(null);
        var pause = new TaskCompletionSource<bool>();
        client.PauseResponses = pause.Task;
        var response = approve ? model.ApproveRestatementCommand.ExecuteAsync(null) : model.RequestRestatementCommand.ExecuteAsync(null);
        model.CurrentRunId = "newly-selected-run";
        pause.SetResult(true);
        await response;
        model.CurrentRunId.Should().Be("newly-selected-run");
        model.CurrentRun.Should().BeNull();
        model.CurrentRestatement.Should().BeNull();
        model.RetainedAmounts.Rows.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompetingLoadIsRefusedWhileEarlierCommandOwnsBusy_AndItsLateResponseCannotChangeNewSelection(bool fail)
    {
        var pause = new TaskCompletionSource<bool>();
        var client = new FakeReportingGovernanceApiClient { GovernedRun = BuildRun("InReview", 1) };
        var model = CreateConfiguredViewModel(client);
        model.CurrentRunId = "run-42";
        await model.LoadGovernedRunCommand.ExecuteAsync(null);
        model.ApprovalDecisionNote = "Independent review.";
        client.PauseResponses = pause.Task;
        if (fail)
            client.TransitionFailure = ApiResponse<GovernedReportingRunDto>.Fail("Old run approval failed", 409);
        var oldCommand = model.ApproveCommand.ExecuteAsync(null);
        model.CurrentRunId = "run-b";
        var newSelectionStatus = model.StatusText;
        model.IsBusy.Should().BeTrue();
        model.LoadGovernedRunCommand.CanExecute(null).Should().BeFalse();
        await model.LoadGovernedRunCommand.ExecuteAsync(null);
        client.ReadRunIds.Should().Equal(new[] { "run-42" }, "the existing busy policy refuses the competing load");
        pause.SetResult(true);
        await oldCommand;
        model.CurrentRunId.Should().Be("run-b");
        model.CurrentRun.Should().BeNull();
        model.ErrorText.Should().BeEmpty();
        model.StatusText.Should().Be(newSelectionStatus);
        model.IsBusy.Should().BeFalse();
        // A real B operation starts only after A relinquishes ownership; no parallel feature is introduced.
        client.PauseResponses = null;
        client.GovernedRun = BuildRun("Draft", 1, runId: "run-b");
        await model.LoadGovernedRunCommand.ExecuteAsync(null);
        model.CurrentRun!.RunId.Should().Be("run-b");
        client.ReadRunIds.Should().Equal("run-42", "run-b");
    }

    private sealed class FakeReportingGovernanceApiClient : IReportingGovernanceApiClient
    {
        public Task<ApiResponse<GovernedReportingRunDto>>? PendingGovernedRead { get; init; }
        public Task? PauseResponses { get; set; }
        public ApiResponse<GovernedReportingRunDto>? TransitionFailure { get; set; }
        public List<string> ReadRunIds { get; } = [];
        public int GovernCalls { get; private set; }

        private async Task<ApiResponse<T>> ReturnResponseAsync<T>(ApiResponse<T> response) where T : class
        {
            if (PauseResponses is { } pause)
                await pause;
            return response;
        }
        public ReportingRunRequestDto? LastReadinessRequest { get; private set; }
        public SecureReportingDeliveryQueueCommand? LastDeliveryRequest { get; private set; }
        public GovernedReportingRunDto GovernedRun { get; set; } = BuildRun("Draft", 1);
        public ReportingRunReview? CurrentReview { get; set; }
        public ReportingRunReview? RetainedReview { get; set; }
        public ApiResponse<ReportingRunReview>? CurrentReviewFailure { get; set; }
        public ApiResponse<ReportingRunReview>? RetainedReviewFailure { get; set; }
        public List<string> CurrentReviewReads { get; } = [];
        public List<(string RunId, string ReviewId)> RetainedReviewReads { get; } = [];
        public string? ApprovedReviewEvidenceId { get; private set; }
        public bool CanGenerateDraft { get; set; } = true;
        public bool CanGenerateFinal { get; set; } = true;
        public IReadOnlyList<string> BlockingReasons { get; set; } = [];
        public ApiResponse<ReportingRunReadinessDto>? ReadinessFailure { get; set; }
        public SecureReportingDistributionCapabilityCatalog DistributionCapabilities { get; set; } =
            BuildDistributionCapabilities();
        public ApiResponse<SecureReportingDistributionCapabilityCatalog>? DistributionCapabilitiesFailure { get; set; }
        public List<SecureReportingDeliveryResponse> DeliveryHistory { get; } = [];
        public List<SecureReportingAccessGrantSummaryResponse> AccessGrantHistory { get; } = [];
        public int DeliveryHistoryReads { get; private set; }
        public int AccessGrantHistoryReads { get; private set; }
        public SecureReportingGrantIssueCommand? LastGrantIssueRequest { get; private set; }
        public string GrantIssueRecipientAccessUri { get; set; } =
            "/portal/reporting/access-grants/grant-issued/exchange#token=one-time-secret";
        public string? LastRevokedGrantId { get; private set; }
        public string? LastRevocationReason { get; private set; }
        public int RunCalls { get; private set; }
        public List<string> TransitionCalls { get; } = [];
        public long? RestatementApprovalExpectedVersion { get; private set; }

        public Task<ApiResponse<ReportingRunReadinessDto>> AssessReadinessAsync(
            ReportingRunRequestDto request,
            CancellationToken ct = default)
        {
            LastReadinessRequest = request;
            if (ReadinessFailure is not null)
            {
                return Task.FromResult(ReadinessFailure);
            }

            var ready = CanGenerateDraft || CanGenerateFinal;
            var response = new ReportingRunReadinessDto(
                "readiness-42",
                DateTimeOffset.Parse("2026-07-01T09:00:00Z"),
                request.Template!,
                request.Parameters!,
                ready ? ReportingRunReadinessStatusDto.Ready : ReportingRunReadinessStatusDto.Blocked,
                CanGenerateDraft,
                CanGenerateFinal,
                [
                    new ReportingRunReadinessCheckDto(
                        "reconciliation",
                        "Reconciliation",
                        ready ? ReportingRunReadinessStatusDto.Ready : ReportingRunReadinessStatusDto.Blocked,
                        ready ? "Checkpoint retained." : "Checkpoint incomplete.",
                        ready ? 0 : 1,
                        BlocksDraft: true,
                        BlocksFinal: true,
                        EvidenceReferences: ["recon-42"])
                ],
                BlockingReasons,
                new string('f', 64));
            return Task.FromResult(ApiResponse<ReportingRunReadinessDto>.Ok(response));
        }

        public Task<ApiResponse<ReportingRunResultDto>> RunAsync(
            ReportingRunRequestDto request,
            CancellationToken ct = default)
        {
            RunCalls++;
            var payload = new WorkstationReportingRunPayload(
                "run-42",
                request.TemplateId,
                "BoardPacket",
                "Completed",
                "Manual",
                request.AsOfDate!.Value.ToString("yyyy-MM-dd"),
                1,
                3,
                3,
                ["report.pdf", "manifest.json"],
                ["Generated"],
                null,
                ResolvedTemplate: request.Template,
                ResolvedParameters: request.Parameters);
            return ReturnResponseAsync(ApiResponse<ReportingRunResultDto>.Ok(new ReportingRunResultDto(payload), 201));
        }

        public Task<ApiResponse<GovernedReportingRunDto>> GetGovernedRunAsync(
            string runId,
            CancellationToken ct = default)
        {
            ReadRunIds.Add(runId);
            return PendingGovernedRead ?? Task.FromResult(ApiResponse<GovernedReportingRunDto>.Ok(GovernedRun));
        }

        public Task<ApiResponse<ReportingRunReview>> GetCurrentReviewAsync(
            string runId,
            CancellationToken ct = default)
        {
            CurrentReviewReads.Add(runId);
            return Task.FromResult(CurrentReviewFailure
                ?? ApiResponse<ReportingRunReview>.Ok(CurrentReview ?? BuildReview(
                    GovernedRun.RunId,
                    GovernedRun.Version,
                    GovernedRun.Snapshot.SnapshotHash,
                    new string('a', 64))));
        }

        public Task<ApiResponse<ReportingRunReview>> GetRetainedReviewAsync(
            string runId,
            string reviewId,
            CancellationToken ct = default)
        {
            RetainedReviewReads.Add((runId, reviewId));
            var evidence = GovernedRun.Approval?.ReviewEvidence;
            return Task.FromResult(RetainedReviewFailure
                ?? ApiResponse<ReportingRunReview>.Ok(RetainedReview ?? BuildReview(
                    runId,
                    evidence?.ReviewedVersion ?? 1,
                    GovernedRun.Snapshot.SnapshotHash,
                    reviewId)));
        }

        public Task<ApiResponse<GovernedReportingRunDto>> GovernCompletedRunAsync(
            string runId,
            CancellationToken ct = default)
        {
            GovernCalls++;
            GovernedRun = BuildRun("Draft", 1, runId: runId);
            return ReturnResponseAsync(ApiResponse<GovernedReportingRunDto>.Ok(GovernedRun, 201));
        }

        public Task<ApiResponse<GovernedReportingRunDto>> ValidateAsync(
            string runId,
            long expectedVersion,
            CancellationToken ct = default) =>
            Transition("validate", "Validated", expectedVersion);

        public Task<ApiResponse<GovernedReportingRunDto>> SubmitAsync(
            string runId,
            long expectedVersion,
            CancellationToken ct = default) =>
            Transition("submit", "InReview", expectedVersion);

        public Task<ApiResponse<GovernedReportingRunDto>> ApproveAsync(
            string runId,
            long expectedVersion,
            string decisionNote,
            string reviewEvidenceId,
            CancellationToken ct = default) =>
            Transition("approve", "Approved", expectedVersion, reviewEvidenceId: reviewEvidenceId);

        public Task<ApiResponse<GovernedReportingRunDto>> ReleaseAsync(
            string runId,
            long expectedVersion,
            CancellationToken ct = default) =>
            Transition("release", "Released", expectedVersion, includeRelease: true);

        public Task<ApiResponse<ReportingGovernanceRestatementDto>> RequestRestatementAsync(
            string runId,
            long expectedVersion,
            string reason,
            CancellationToken ct = default)
        {
            var request = new ReportingGovernanceRestatementDto(
                "restatement-42",
                runId,
                GovernedRun.SeriesId,
                GovernedRun.Revision,
                expectedVersion,
                reason,
                [new ReportingGovernanceChangedLineDto("nav", "100", "101", ["journal-8"])],
                Authority("maker@example.test", "RequestRestatement"),
                DateTimeOffset.Parse("2026-07-02T10:00:00Z"),
                "PendingApproval",
                1,
                null,
                null,
                null,
                [],
                ActionAvailability:
                [
                    new ReportingGovernanceActionAvailabilityDto(
                        "ApproveRestatement",
                        IsAllowed: true,
                        BlockedReason: null,
                        ExpectedVersion: 1)
                ]);
            return ReturnResponseAsync(ApiResponse<ReportingGovernanceRestatementDto>.Ok(request, 201));
        }

        public Task<ApiResponse<ReportingGovernanceRestatementApprovalDto>> ApproveRestatementAsync(
            string requestId,
            long expectedVersion,
            CancellationToken ct = default)
        {
            RestatementApprovalExpectedVersion = expectedVersion;
            var request = new ReportingGovernanceRestatementDto(
                requestId,
                GovernedRun.RunId,
                GovernedRun.SeriesId,
                GovernedRun.Revision,
                GovernedRun.Version,
                "Late administrator adjustment with retained journal evidence.",
                [],
                Authority("maker@example.test", "RequestRestatement"),
                DateTimeOffset.Parse("2026-07-02T10:00:00Z"),
                "Approved",
                expectedVersion + 1,
                Authority("checker@example.test", "ApproveRestatement"),
                DateTimeOffset.Parse("2026-07-02T11:00:00Z"),
                "run-42-r2",
                [],
                ActionAvailability:
                [
                    new ReportingGovernanceActionAvailabilityDto(
                        "ApproveRestatement",
                        IsAllowed: false,
                        BlockedReason: "Restatement request is already approved.",
                        ExpectedVersion: expectedVersion + 1)
                ]);
            var draft = BuildRun(
                "Draft",
                version: 1,
                revision: 2,
                runId: "run-42-r2",
                restatementOfRunId: "run-42");
            GovernedRun = draft;
            return ReturnResponseAsync(ApiResponse<ReportingGovernanceRestatementApprovalDto>.Ok(
                new ReportingGovernanceRestatementApprovalDto(request, draft)));
        }

        public Task<ApiResponse<SecureReportingDistributionCapabilityCatalog>> GetDistributionCapabilitiesAsync(
            CancellationToken ct = default) =>
            Task.FromResult(
                DistributionCapabilitiesFailure
                ?? ApiResponse<SecureReportingDistributionCapabilityCatalog>.Ok(DistributionCapabilities));

        public Task<ApiResponse<SecureReportingDeliveryResponse[]>> ListDeliveriesAsync(
            string runId,
            CancellationToken ct = default)
        {
            DeliveryHistoryReads++;
            return Task.FromResult(ApiResponse<SecureReportingDeliveryResponse[]>.Ok(
                DeliveryHistory.Where(delivery => delivery.RunId == runId).ToArray()));
        }

        public Task<ApiResponse<SecureReportingDeliveryResponse>> QueueDeliveryAsync(
            SecureReportingDeliveryQueueCommand request,
            CancellationToken ct = default)
        {
            LastDeliveryRequest = request;
            var response = new SecureReportingDeliveryResponse(
                "delivery-job-1",
                request.RunId,
                "package-run-42-v1",
                "1",
                new string('9', 64),
                request.DistributionId,
                request.TransportId,
                request.RecipientPrincipalId ?? "board-reviewers",
                request.Destination,
                request.Subject,
                "Queued",
                0,
                request.MaxAttempts,
                DateTimeOffset.Parse("2026-07-03T10:00:00Z"),
                DateTimeOffset.Parse("2026-07-03T10:00:00Z"),
                DateTimeOffset.Parse("2026-07-03T10:00:00Z"),
                null,
                null,
                null,
                null,
                []);
            DeliveryHistory.Add(response);
            return Task.FromResult(ApiResponse<SecureReportingDeliveryResponse>.Ok(response));
        }

        public Task<ApiResponse<SecureReportingGrantResponse>> IssueAccessGrantAsync(
            SecureReportingGrantIssueCommand request,
            CancellationToken ct = default)
        {
            LastGrantIssueRequest = request;
            var expiresAt = DateTimeOffset.Parse("2026-07-03T10:30:00Z");
            var response = new SecureReportingGrantResponse(
                "grant-issued",
                GrantIssueRecipientAccessUri,
                expiresAt,
                request.RecipientPrincipalId ?? "board-reviewers",
                request.RunId,
                "package-run-42-v1",
                request.ArtifactIds ?? []);
            AccessGrantHistory.Add(new SecureReportingAccessGrantSummaryResponse(
                response.GrantId,
                response.RunId,
                response.PackageId,
                response.Audience,
                false,
                response.ArtifactIds,
                "Active",
                DateTimeOffset.Parse("2026-07-03T10:00:00Z"),
                response.ExpiresAtUtc,
                request.MaxUses ?? 1,
                UseCount: 0,
                LastUsedAtUtc: null,
                RevokedAtUtc: null,
                RevokedBy: null,
                RevocationReason: null));
            return Task.FromResult(ApiResponse<SecureReportingGrantResponse>.Ok(response));
        }

        public Task<ApiResponse<SecureReportingAccessGrantSummaryResponse[]>> ListAccessGrantsAsync(
            string runId,
            CancellationToken ct = default)
        {
            AccessGrantHistoryReads++;
            return Task.FromResult(ApiResponse<SecureReportingAccessGrantSummaryResponse[]>.Ok(
                AccessGrantHistory.Where(grant => grant.RunId == runId).ToArray()));
        }

        public Task<ApiResponse<SecureReportingGrantRevocationResponse>> RevokeAccessGrantAsync(
            string grantId,
            string reason,
            CancellationToken ct = default)
        {
            LastRevokedGrantId = grantId;
            LastRevocationReason = reason;
            var index = AccessGrantHistory.FindIndex(grant => grant.GrantId == grantId);
            if (index >= 0)
            {
                var grant = AccessGrantHistory[index];
                AccessGrantHistory[index] = grant with
                {
                    State = "Revoked",
                    RevokedAtUtc = DateTimeOffset.Parse("2026-07-03T10:10:00Z"),
                    RevokedBy = "checker@example.test",
                    RevocationReason = reason
                };
            }

            return Task.FromResult(ApiResponse<SecureReportingGrantRevocationResponse>.Ok(
                new SecureReportingGrantRevocationResponse(grantId, Revoked: index >= 0)));
        }

        private Task<ApiResponse<GovernedReportingRunDto>> Transition(
            string action,
            string state,
            long expectedVersion,
            bool includeRelease = false,
            string? reviewEvidenceId = null)
        {
            TransitionCalls.Add($"{action}:{expectedVersion}");
            if (string.Equals(action, "approve", StringComparison.Ordinal))
                ApprovedReviewEvidenceId = reviewEvidenceId;
            var reviewEvidence = reviewEvidenceId is null
                ? null
                : new ReportingGovernanceReviewEvidenceDto(
                    reviewEvidenceId,
                    expectedVersion,
                    "WithinTolerance",
                    "NotConfigured");
            GovernedRun = BuildRun(
                state,
                expectedVersion + 1,
                GovernedRun.Revision,
                includeRelease,
                GovernedRun.RunId,
                GovernedRun.RestatementOfRunId,
                reviewEvidence: reviewEvidence);
            return ReturnResponseAsync(TransitionFailure ?? ApiResponse<GovernedReportingRunDto>.Ok(GovernedRun));
        }
    }
}
