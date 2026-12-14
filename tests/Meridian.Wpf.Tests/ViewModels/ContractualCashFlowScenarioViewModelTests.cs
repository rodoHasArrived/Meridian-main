#if WINDOWS
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.SecurityMaster;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels.CashFlows;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class ContractualCashFlowScenarioViewModelTests
{
    private static readonly Guid Subject = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static ContractualCashFlowEvidence Evidence(string output) => new("contractual-cashflow-v1", "m1", "p1", "k1", "in-1", output, "terms-1", "7", false, [], [], []);

    private static ContractualCashFlowResult Calculated(string output = "out-1") => new(
        [new("e1", "coupon", "p1", new DateOnly(2027, 1, 31), new DateOnly(2026, 7, 31), new DateOnly(2027, 1, 31),
            1000000m, 25000.123456789012m, 0m, 0m, 0m, 0m, 0m, 0m, 1000000m, CashFlowLegDirection.Receive)],
        [new(CashFlowExerciseSide.Call, new DateOnly(2027, 1, 31), "coupon", new DateOnly(2028, 1, 31), CashFlowExerciseStyle.Bermudan,
            [new DateOnly(2027, 1, 31), new DateOnly(2027, 7, 31)], "NYB")],
        [], [], Evidence(output));

    private static ContractualCashFlowResult Blocked() => new([], [], [], [new("CurvePinRequired", "Pin the SOFR curve.", "float")], Evidence("none"));

    [Theory]
    [InlineData("Up100,Up200")]
    [InlineData("999")]
    public void UnsupportedScenario_CannotBuildPreviewRequest(string input)
    {
        var view = new ContractualCashFlowScenarioViewModel(Substitute.For<IWorkstationContractualCashFlowApiClient>(),
            ContractualCashFlowSubjectKinds.Security, Subject, "Synthetic bond")
        {
            KnowledgeCutoff = "2026-10-31T09:30:00Z", RateScenario = input
        };

        view.TryBuildRequest(out var refusal).Should().BeNull();
        refusal.Should().Be("Choose a supported rate scenario.");
    }

    [Fact]
    public async Task Preview_ShowsExactAmounts_BlocksRetentionWhileBlocked_AndInvalidatesOnEdit()
    {
        var client = Substitute.For<IWorkstationContractualCashFlowApiClient>();
        client.PreviewAsync(ContractualCashFlowSubjectKinds.Security, Subject, Arg.Any<ContractualCashFlowRequest>(), Arg.Any<CancellationToken>()).Returns(_ => ApiResponse<ContractualCashFlowResult>.Ok(Blocked()), _ => ApiResponse<ContractualCashFlowResult>.Ok(Calculated()));
        var view = new ContractualCashFlowScenarioViewModel(client, ContractualCashFlowSubjectKinds.Security, Subject, "ACME 5 2030")
        {
            ValuationDate = new DateTime(2026, 10, 31), KnowledgeCutoff = "2026-10-31T09:30:00Z", RateScenario = "Up200"
        };

        await view.PreviewCommand.ExecuteAsync(null);
        view.IsBlocked.Should().BeTrue();
        view.Blockers.Should().ContainSingle().Which.Should().Contain("CurvePinRequired (float)");
        view.CanRetain.Should().BeFalse();

        await view.PreviewCommand.ExecuteAsync(null);
        view.Events.Should().ContainSingle().Which.CashInterest.Should().Be("25000.123456789012");
        view.Exercises.Should().ContainSingle().Which.Dates.Should().Equal("2027-01-31", "2027-07-31");
        view.CanRetain.Should().BeTrue();
        var firstRunId = view.PendingRunId;

        view.RateScenario = "Down100";
        view.HasResult.Should().BeFalse("an edit invalidates the previewed result");
        view.PendingRunId.Should().NotBe(firstRunId, "an edit binds a fresh run identity");
    }

    [Fact]
    public async Task RetainRun_SendsPendingIdentityAndPreviewedRequest_ThenReplayVerifiesByOutputHash()
    {
        var client = Substitute.For<IWorkstationContractualCashFlowApiClient>();
        client.PreviewAsync(ContractualCashFlowSubjectKinds.Loan, Subject, Arg.Any<ContractualCashFlowRequest>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<ContractualCashFlowResult>.Ok(Calculated("out-2")));
        CreateContractualCashFlowRunRequest? sent = null;
        client.RetainRunAsync(ContractualCashFlowSubjectKinds.Loan, Subject, Arg.Any<CreateContractualCashFlowRunRequest>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => { var kind = callInfo.ArgAt<string>(0); var id = callInfo.ArgAt<Guid>(1); var request = callInfo.ArgAt<CreateContractualCashFlowRunRequest>(2); return ApiResponse<ContractualCashFlowRun>.Ok(
                new ContractualCashFlowRun(request.RunId, kind, id, new DateTimeOffset(2026, 10, 31, 10, 0, 0, TimeSpan.Zero),
                    new ContractualCashFlowContract(new DateOnly(2026, 1, 1), new DateOnly(2030, 1, 1), "USD", []), request.Projection, Calculated("out-1"), "operator-a")); }).AndDoes(callInfo => { var request = callInfo.ArgAt<CreateContractualCashFlowRunRequest>(2); sent = request; });
        var view = new ContractualCashFlowScenarioViewModel(client, ContractualCashFlowSubjectKinds.Loan, Subject, "Facility A")
        {
            ValuationDate = new DateTime(2026, 10, 31), KnowledgeCutoff = "2026-10-31T00:00:00Z", PrepaymentEnabled = true,
            PrepaymentStreamId = "principal", PrepaymentStart = new DateTime(2027, 1, 1), PrepaymentEnd = new DateTime(2028, 1, 1), PrepaymentMethod = "Cpr", PrepaymentValue = "0.06"
        };

        await view.PreviewCommand.ExecuteAsync(null);
        var pending = view.PendingRunId;
        await view.RetainRunCommand.ExecuteAsync(null);

        sent.Should().NotBeNull();
        sent!.RunId.Should().Be(pending);
        sent.Projection.Prepayments.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new CashFlowPrepaymentAssumption("principal", new DateOnly(2027, 1, 1), new DateOnly(2028, 1, 1), CashFlowPrepaymentMethod.Cpr, 0.06m));
        sent.Projection.RateScenario.Should().Be(StructuredCashFlowScenario.Base);
        view.RunText.Should().Contain("operator-a");
        view.CanRetain.Should().BeFalse("the run is already retained");

        client.GetRunAsync(ContractualCashFlowSubjectKinds.Loan, Subject, pending, Arg.Any<CancellationToken>())
            .Returns(ApiResponse<ContractualCashFlowRun>.Ok(view.Run!));
        view.RunIdText = pending.ToString("D");
        await view.LoadRunCommand.ExecuteAsync(null);
        view.LoadedRunText.Should().Contain("1 events").And.Contain("out-1");

        await view.VerifyReplayCommand.ExecuteAsync(null);
        view.ReplayStatusText.Should().Be("Replay differs: retained output out-1, current out-2. Source terms unchanged.");

        var other = Guid.NewGuid();
        client.CompareRunsAsync(ContractualCashFlowSubjectKinds.Loan, Subject, pending, other, Arg.Any<CancellationToken>())
            .Returns(ApiResponse<ContractualCashFlowRunComparison>.Ok(new(ContractualCashFlowSubjectKinds.Loan, Subject, pending, other, true, false, false, "out-1", "out-2",
                [new(new DateOnly(2027, 1, 31), "coupon", 25000m, 25125.5m)], [new("RightOnly", "CurvePinRequired", "Pin the SOFR curve.", "float")])));
        view.CompareRunsCommand.CanExecute(null).Should().BeFalse("no comparison run named yet");
        view.CompareRunIdText = pending.ToString("D");
        await view.CompareRunsCommand.ExecuteAsync(null);
        view.StatusText.Should().Contain("two different retained runs");
        view.CompareRunIdText = other.ToString("D");
        await view.CompareRunsCommand.ExecuteAsync(null);
        view.ComparisonText.Should().Contain("REPLAY FAILED").And.Contain("different requests").And.Contain("125.5");
        view.CashDeltas.Should().ContainSingle().Which.Delta.Should().Be(125.5m);
        view.BlockerDeltas.Should().ContainSingle().Which.Should().Be("Only in second: CurvePinRequired (float): Pin the SOFR curve.");

        await view.LoadRunCommand.ExecuteAsync(null);
        view.ComparisonText.Should().BeEmpty("a comparison belongs to the pair it was computed for");
        view.CashDeltas.Should().BeEmpty();
        view.BlockerDeltas.Should().BeEmpty();
    }

    [Fact]
    public async Task ExerciseSelection_CarriesItsOwnNoticeDate_DefaultingToTheExerciseDate_AndRefusesALateNotice()
    {
        var client = Substitute.For<IWorkstationContractualCashFlowApiClient>();
        client.PreviewAsync(ContractualCashFlowSubjectKinds.Security, Subject, Arg.Any<ContractualCashFlowRequest>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<ContractualCashFlowResult>.Ok(Calculated()));
        var view = new ContractualCashFlowScenarioViewModel(client, ContractualCashFlowSubjectKinds.Security, Subject, "ACME 5 2030")
        {
            ValuationDate = new DateTime(2026, 10, 31), KnowledgeCutoff = "2026-10-31T09:30:00Z"
        };
        await view.PreviewCommand.ExecuteAsync(null);
        var choice = view.Exercises.Should().ContainSingle().Subject;
        choice.Include = true;
        choice.ExerciseDate = "2027-07-31";
        choice.Amount = "1000000";
        choice.NoticeEvidenceId = " 3f2504e0-4f89-11d3-9a0c-0305e82c3301 ";

        var selected = view.TryBuildRequest(out var refusal)!.Exercises.Should().ContainSingle().Subject;
        refusal.Should().BeNull();
        selected.NoticeDate.Should().Be(new DateOnly(2027, 7, 31), "a blank notice date notices on the exercise date");
        selected.HypotheticalNotice.Should().BeFalse();
        selected.NoticeEvidenceId.Should().Be("3f2504e0-4f89-11d3-9a0c-0305e82c3301");

        choice.NoticeDate = "2027-06-30";
        view.TryBuildRequest(out refusal)!.Exercises![0].NoticeDate.Should().Be(new DateOnly(2027, 6, 30), "the notice date is sent separately from the exercise date");

        choice.NoticeDate = "2027-08-01";
        view.TryBuildRequest(out refusal).Should().BeNull();
        refusal.Should().Contain("cannot follow its exercise date");

        choice.NoticeDate = "June 2027";
        view.TryBuildRequest(out refusal).Should().BeNull();
        refusal.Should().Contain("yyyy-MM-dd");
    }

    [Fact]
    public async Task RetainedRuns_ListFromPackets_OpenAndCompareSelectedRows_AndRefreshAfterRetaining()
    {
        var newer = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var older = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var broken = Guid.Parse("44444444-4444-4444-4444-444444444444");
        var cutoff = new DateTimeOffset(2026, 10, 31, 9, 30, 0, TimeSpan.Zero);
        ContractualCashFlowRunSummary Summary(Guid id, StructuredCashFlowScenario scenario) => new(id, true, null, cutoff.AddHours(1), "operator-a",
            new DateOnly(2026, 10, 31), cutoff, null, scenario, null, false, 0, 1, 0, "USD", 4, -1250.5m, $"{id:N}-out", "terms-1", "7");
        var client = Substitute.For<IWorkstationContractualCashFlowApiClient>();
        client.ListRunsAsync(ContractualCashFlowSubjectKinds.Security, Subject, Arg.Any<CancellationToken>()).Returns(
            _ => ApiResponse<ContractualCashFlowRunSummary[]>.Ok([]),
            _ => ApiResponse<ContractualCashFlowRunSummary[]>.Ok([Summary(newer, StructuredCashFlowScenario.Up200), Summary(older, StructuredCashFlowScenario.Base),
                new ContractualCashFlowRunSummary(broken, false, "failed verification")]));
        var request = new ContractualCashFlowRequest(new DateOnly(2026, 10, 31), cutoff);
        client.GetRunAsync(ContractualCashFlowSubjectKinds.Security, Subject, newer, Arg.Any<CancellationToken>())
            .Returns(ApiResponse<ContractualCashFlowRun>.Ok(new ContractualCashFlowRun(newer, ContractualCashFlowSubjectKinds.Security, Subject, cutoff,
                new ContractualCashFlowContract(new DateOnly(2026, 1, 1), new DateOnly(2027, 1, 1), "USD", []), request, Calculated(), "operator-a")));
        client.CompareRunsAsync(ContractualCashFlowSubjectKinds.Security, Subject, newer, older, Arg.Any<CancellationToken>())
            .Returns(ApiResponse<ContractualCashFlowRunComparison>.Ok(new ContractualCashFlowRunComparison(ContractualCashFlowSubjectKinds.Security, Subject, newer, older,
                true, true, false, "a", "b", [], [])));
        var view = new ContractualCashFlowScenarioViewModel(client, ContractualCashFlowSubjectKinds.Security, Subject, "ACME 5 2030");

        await view.RefreshRunsCommand.ExecuteAsync(null);
        view.RetainedRuns.Should().BeEmpty();
        view.RetainedRunsStatusText.Should().Contain("No runs retained");

        await view.RefreshRunsCommand.ExecuteAsync(null);
        view.RetainedRuns.Select(r => r.RunId).Should().Equal(newer, older, broken);
        view.RetainedRuns[0].Request.Should().Contain("Up200").And.Contain("1 prepayment(s)");
        view.RetainedRuns[0].NetCash.Should().Be("-1250.5 USD");
        view.RetainedRuns[2].Request.Should().Contain("Unverifiable: failed verification");

        view.SelectedRetainedRun = view.RetainedRuns[2];
        view.OpenSelectedRunCommand.CanExecute(null).Should().BeFalse("an unverifiable packet cannot be opened");
        view.SelectedRetainedRun = view.RetainedRuns[0];
        view.CompareSelectedRunCommand.CanExecute(null).Should().BeFalse("nothing is open to compare with yet");
        await view.OpenSelectedRunCommand.ExecuteAsync(null);
        view.LoadedRun!.RunId.Should().Be(newer);
        view.RunIdText.Should().Be(newer.ToString("D"));

        view.SelectedRetainedRun = view.RetainedRuns[1];
        await view.CompareSelectedRunCommand.ExecuteAsync(null);
        view.Comparison!.RightRunId.Should().Be(older);
        view.CompareRunIdText.Should().Be(older.ToString("D"));
    }

    [Fact]
    public async Task RetainedRuns_DeniedListingIsExplainedWithoutBlockingPreview()
    {
        var client = Substitute.For<IWorkstationContractualCashFlowApiClient>();
        client.ListRunsAsync(ContractualCashFlowSubjectKinds.Loan, Subject, Arg.Any<CancellationToken>())
            .Returns(ApiResponse<ContractualCashFlowRunSummary[]>.Fail("Forbidden", statusCode: 403));
        var view = new ContractualCashFlowScenarioViewModel(client, ContractualCashFlowSubjectKinds.Loan, Subject, "Facility A");

        await view.RefreshRunsCommand.ExecuteAsync(null);

        view.RetainedRunsStatusText.Should().Contain("lacks the view permission");
        view.RetainedRuns.Should().BeEmpty();
        view.PreviewCommand.CanExecute(null).Should().BeTrue();
    }
}
#endif
