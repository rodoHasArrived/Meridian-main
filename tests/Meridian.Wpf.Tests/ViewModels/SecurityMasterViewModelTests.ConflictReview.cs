#if WINDOWS
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Wpf.Models;
using Meridian.Wpf.Services;
using Meridian.Wpf.Tests.Support;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed partial class SecurityMasterViewModelTests
{
    [Fact]
    public void LateManualResolutionNeverReselectsThePreviousSecurity()
    {
        WpfTestThread.Run(async () =>
        {
            var fixture = ReadReviewFixture();
            var conflict = ReviewSnapshot(fixture).ConflictAssessments[0].Conflict;
            var pending = new TaskCompletionSource<SecurityMasterConflict?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var workflow = new StubSecurityMasterOperatorWorkflowClient(
                new SecurityMasterIngestStatusResponse { RetrievedAtUtc = DateTimeOffset.UnixEpoch }, [conflict])
            {
                PendingResolution = pending.Task
            };
            var client = new StubWorkstationSecurityMasterApiClient
            {
                SnapshotFactory = (id, _) => CreateTrustSnapshot(id, assessments: id == fixture.SecurityId
                    ? [CreateAssessment(id, conflict.ConflictId)] : [])
            };
            using var model = CreateViewModel(CreateNavigationService(), client, workflow);
            await WaitForConditionAsync(() => model.OpenConflictCount == 1);
            await model.LoadSelectedTrustSnapshotAsync(fixture.SecurityId);
            var old = model.DismissConflictCommand.ExecuteAsync(null);
            workflow.LastResolution.Should().Be("Dismiss");
            var next = Guid.NewGuid();
            await model.LoadSelectedTrustSnapshotAsync(next);
            model.ConflictNoteText = "Note for the new selection";
            pending.SetResult(conflict with { Status = "Dismissed" });
            await old;
            model.SelectedSecurity!.SecurityId.Should().Be(next);
            model.ConflictNoteText.Should().Be("Note for the new selection");
        });
    }

    private sealed record ReviewRow(Guid ConflictId, bool IsBulkEligible, string? BulkIneligibilityReason);
    private sealed record ReviewFixture(Guid SecurityId, string FundProfileId, ReviewRow[] Rows,
        BulkResolveSecurityMasterConflictsResult Result);

    private static ReviewFixture ReadReviewFixture() =>
        JsonSerializer.Deserialize<ReviewFixture>(
            File.ReadAllText(Path.Combine(RunMatUiAutomationFacade.ResolveRepoRoot(), "tests", "fixtures",
                "workstation", "security-conflict-review.json")), JsonSerializerOptions.Web)!;

    private static SecurityMasterTrustSnapshotDto ReviewSnapshot(ReviewFixture fixture) =>
        CreateTrustSnapshot(fixture.SecurityId,
            downstreamImpact: CreateDownstreamImpact(true, SecurityMasterImpactSeverity.None)
                with { FundProfileId = fixture.FundProfileId },
            assessments: fixture.Rows.Select(row =>
                CreateAssessment(fixture.SecurityId, row.ConflictId, isBulkEligible: row.IsBulkEligible)
                    with { BulkIneligibilityReason = row.BulkIneligibilityReason }).ToArray());

    private static async Task SelectFundAsync(FundContextService funds, string id)
    {
        await funds.UpsertProfileAsync(new FundProfileDetail(id, id, id, "USD", "accounting", "FundAccountingConfigure",
            FundLedgerScope.Consolidated));
        await funds.SelectFundProfileAsync(id);
    }

    [Theory]
    [InlineData(true, "usage")]
    [InlineData(false, "usage")]
    [InlineData(true, "model")]
    [InlineData(false, "model")]
    [InlineData(true, "entitlement")]
    [InlineData(false, "entitlement")]
    public void RejectsForeignFundEvidenceForTheSameSecurity(bool embedded, string field)
    {
        WpfTestThread.Run(async () =>
        {
            var fixture = ReadReviewFixture();
            var funds = CreateFundContextService();
            await SelectFundAsync(funds, fixture.FundProfileId);
            var snapshot = ReviewSnapshot(fixture);
            var passport = CreateInstrumentPassport(snapshot);
            var operating = passport.OperatingModel!;
            var wrong = field switch
            {
                "usage" => passport with { Usage = passport.Usage with { FundProfileId = "foreign" } },
                "model" => passport with { OperatingModel = operating with { FundProfileId = "foreign" } },
                _ => passport with
                {
                    OperatingModel = operating with
                    {
                        EntitlementApplicability = [operating.EntitlementApplicability.Single() with { FundProfileId = "foreign" }]
                    }
                }
            };
            var client = new StubWorkstationSecurityMasterApiClient
            {
                SnapshotFactory = (_, _) => snapshot with { InstrumentPassport = embedded ? wrong : null },
                PassportFactory = (_, _) => wrong
            };
            using var model = CreateViewModel(CreateNavigationService(), client, funds: funds);
            await model.LoadSelectedTrustSnapshotAsync(fixture.SecurityId);
            model.SelectedInstrumentPassport.Should().BeNull();
            if (embedded)
            {
                model.SelectedTrustSnapshot.Should().BeNull();
                model.CanApplyBulkRecommendedResolutions.Should().BeFalse();
                model.TrustSnapshotErrorText.Should().Contain("did not match");
            }
            else
            {
                model.SelectedTrustSnapshot.Should().NotBeNull();
                model.InstrumentPassportErrorText.Should().Contain("did not match");
            }
        });
    }

    [Fact]
    public void BulkReviewUsesScopedServerAssessmentsAndRefreshesOnce()
    {
        WpfTestThread.Run(async () =>
        {
            var fixture = ReadReviewFixture();
            var funds = CreateFundContextService();
            await SelectFundAsync(funds, fixture.FundProfileId);
            var reads = 0;
            var client = new StubWorkstationSecurityMasterApiClient
            {
                SnapshotFactory = (_, fund) =>
                {
                    fund.Should().Be(fixture.FundProfileId);
                    return ReviewSnapshot(++reads == 1 ? fixture : fixture with { Rows = [fixture.Rows[1]] });
                },
                BulkResolveResult = fixture.Result
            };
            using var model = CreateViewModel(CreateNavigationService(), client, funds: funds);
            await model.LoadSelectedTrustSnapshotAsync(fixture.SecurityId);
            model.BulkPreviewSummaryText.Should().Contain("2 of 3").And.Contain(fixture.Rows[1].BulkIneligibilityReason!);
            model.ShowBulkEligibleConflictsOnly = true;
            model.FilteredConflicts.Should().HaveCount(2);
            model.ShowBulkEligibleConflictsOnly = false;
            await model.ApplyBulkRecommendedResolutionsCommand.ExecuteAsync(null);

            client.BulkRequestCount.Should().Be(1);
            client.LastBulkRequest!.FundProfileId.Should().Be(fixture.FundProfileId);
            client.LastBulkRequest.ConflictIds.Should().Equal(fixture.Rows[0].ConflictId, fixture.Rows[2].ConflictId);
            reads.Should().Be(2);
            model.BulkPreviewSummaryText.Should().Contain("1 of 2").And.Contain(fixture.Result.SkippedReasons.Values.Single());
            model.CanApplyBulkRecommendedResolutions.Should().BeFalse();
            model.FilteredConflicts.Should().ContainSingle();
        });
    }

    [Fact]
    public void DeniedResolutionRetainsRowsAndScopeChangeCancelsAnInFlightAttempt()
    {
        WpfTestThread.Run(async () =>
        {
            var fixture = ReadReviewFixture();
            var funds = CreateFundContextService();
            await SelectFundAsync(funds, fixture.FundProfileId);
            var pending = new TaskCompletionSource<ApiResponse<BulkResolveSecurityMasterConflictsResult>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var attempts = 0;
            var token = CancellationToken.None;
            var client = new StubWorkstationSecurityMasterApiClient
            {
                SnapshotFactory = (_, fund) => ReviewSnapshot(fixture with { FundProfileId = fund! }),
                BulkResponse = ct =>
                {
                    token = ct;
                    return ++attempts == 1
                        ? Task.FromResult(ApiResponse<BulkResolveSecurityMasterConflictsResult>.Fail("private reason", 403))
                        : pending.Task;
                }
            };
            using var model = CreateViewModel(CreateNavigationService(), client, funds: funds);
            await model.LoadSelectedTrustSnapshotAsync(fixture.SecurityId);
            await model.ApplyBulkRecommendedResolutionsCommand.ExecuteAsync(null);
            model.BulkPreviewSummaryText.Should().Contain("Permission denied").And.NotContain("private reason");
            model.FilteredConflicts.Should().HaveCount(3);
            var applying = model.ApplyBulkRecommendedResolutionsCommand.ExecuteAsync(null);
            model.ApplyBulkRecommendedResolutionsCommand.CanExecute(null).Should().BeFalse();
            funds.ClearCurrentFund();
            token.IsCancellationRequested.Should().BeTrue();
            model.SelectedTrustSnapshot.Should().BeNull();
            model.CanResolveSelectedConflict.Should().BeFalse();
            model.CanApplyBulkRecommendedResolutions.Should().BeFalse();
            await SelectFundAsync(funds, "fund-beta");
            await model.LoadSelectedTrustSnapshotAsync(fixture.SecurityId);
            pending.SetResult(ApiResponse<BulkResolveSecurityMasterConflictsResult>.Ok(fixture.Result));
            await applying;
            model.SelectedTrustSnapshot!.DownstreamImpact.FundProfileId.Should().Be("fund-beta");
            model.CanApplyBulkRecommendedResolutions.Should().BeTrue();
            model.BulkPreviewSummaryText.Should().NotContain("resolved");
            client.BulkRequestCount.Should().Be(2);
        });
    }

    [Fact]
    public void SameSecurityInAnotherFundRejectsLateAndMismatchedSnapshots()
    {
        WpfTestThread.Run(async () =>
        {
            var fixture = ReadReviewFixture();
            var other = fixture with { FundProfileId = "fund-beta", Rows = [fixture.Rows[1]] };
            var funds = CreateFundContextService();
            await SelectFundAsync(funds, fixture.FundProfileId);
            var first = new TaskCompletionSource<SecurityMasterTrustSnapshotDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var token = CancellationToken.None;
            var reads = 0;
            var client = new StubWorkstationSecurityMasterApiClient
            {
                SnapshotAsyncFactory = (_, fund, ct) =>
                {
                    if (fund == fixture.FundProfileId)
                    {
                        token = ct;
                        return first.Task;
                    }

                    return Task.FromResult<SecurityMasterTrustSnapshotDto?>(ReviewSnapshot(++reads == 1 ? other : fixture));
                }
            };
            using var model = CreateViewModel(CreateNavigationService(), client, funds: funds);
            var old = model.LoadSelectedTrustSnapshotAsync(fixture.SecurityId);
            await SelectFundAsync(funds, other.FundProfileId);
            token.IsCancellationRequested.Should().BeTrue();
            await model.LoadSelectedTrustSnapshotAsync(other.SecurityId);
            first.SetResult(ReviewSnapshot(fixture));
            await old;
            model.SelectedTrustSnapshot!.DownstreamImpact.FundProfileId.Should().Be(other.FundProfileId);
            model.BulkPreviewSummaryText.Should().Contain("0 of 1");
            await model.RefreshSelectedTrustSnapshotCommand.ExecuteAsync(null);
            model.SelectedTrustSnapshot.Should().BeNull();
            model.TrustSnapshotErrorText.Should().Contain("did not match");
            model.CanApplyBulkRecommendedResolutions.Should().BeFalse();
        });
    }
}
#endif
