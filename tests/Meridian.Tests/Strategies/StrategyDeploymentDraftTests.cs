using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Fixture = Meridian.Tests.Strategies.StrategyRunResearchComparisonTests;
using Tokens = Meridian.Contracts.Workstation.StrategyDeploymentDraftTokens;

namespace Meridian.Tests.Strategies;

/// <summary>
/// A deployment draft is read against the run it would be promoted from. The source backtest in
/// these tests started with 1,000,000 and its largest drawdown was 0.08 of equity, so every
/// expected figure below is worked by hand from those two numbers and the draft's own:
///   planned 250,000   -> ratio 250,000 / 1,000,000 = 0.25, drawdown 0.08 x 250,000   = 20,000
///   planned 2,500,000 -> ratio 2.5,                        drawdown 0.08 x 2,500,000 = 200,000
/// None is taken from the service under test.
/// </summary>
public sealed class StrategyDeploymentDraftTests : IDisposable
{
    private static readonly StrategyRunReadScope Scope = new("tenant-a", "company-a");
    private static readonly StrategyRunReadScope OtherScope = new("tenant-b", "company-b");
    private static readonly Guid Account = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherAccount = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private const string Operator = "operator-1";
    private const string VaultReference = "evidence://evidence-vault/ev-0123456789abcdef01234567";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", "deployment-drafts", Guid.NewGuid().ToString("N"));
    private readonly StrategyRunStore _runs = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly JsonlStrategyDeploymentDraftStore _store;
    private readonly JsonlPromotionRecordStore _promotionRecords;
    private readonly StrategyDeploymentDraftService _service;

    public StrategyDeploymentDraftTests()
    {
        _store = new JsonlStrategyDeploymentDraftStore(_root);
        _promotionRecords = new JsonlPromotionRecordStore(
            Path.Combine(_root, "promotion-history"), NullLogger<JsonlPromotionRecordStore>.Instance);
        _service = new StrategyDeploymentDraftService(_runs, _store, _promotionRecords, gate: null, _time);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Draft_IsBoundToItsSourceRun_AndReadsCapitalAgainstIt()
    {
        var run = await RecordAsync(Backtest());

        var draft = await CreateAsync(Request(plannedCapital: 250_000m, lossTolerance: 25_000m));

        draft.Status.Should().Be(Tokens.StatusOpen);
        draft.SourceRunId.Should().Be(run.RunId);
        draft.SourceRunMode.Should().Be("Backtest");
        draft.TargetMode.Should().Be(Tokens.TargetPaper);
        draft.Current.Revision.Should().Be(1);
        draft.Current.SourceInputHashSha256.Should().Be(run.InputHashSha256);
        draft.Current.SourceStrategyArtifactId.Should().Be(run.StrategyArtifactId);
        draft.Current.RevisedBy.Should().Be(Operator);
        draft.Current.RevisedAt.Should().Be(_time.GetUtcNow());
        draft.Capital.Should().Be(new StrategyDeploymentDraftCapitalDto(
            PlannedCapital: 250_000m,
            SourceCapital: 1_000_000m,
            CapitalRatio: 0.25m,
            SourceMaxDrawdownFraction: 0.08m,
            DrawdownAtPlannedCapital: 20_000m,
            LossTolerance: 25_000m,
            OtherOpenDrafts: 0,
            OtherOpenDraftsCapital: 0m));
        draft.Findings.Should().NotContain(finding => finding.Severity == Tokens.SeverityBlocking);
        draft.Findings.Select(finding => finding.Code).Should().Contain(Tokens.FindingNotEnforced);
        draft.Readiness.Should().Be(Tokens.ReadinessCitable);
        draft.EvidenceReference.Should().Be($"DEPLOYMENT_DRAFT:deployment-draft/{draft.DraftId}@1");
        draft.Gate.Read.Should().BeFalse("no gate reader was supplied, so nothing is known of the gate");
        draft.Approval.Should().BeNull();
    }

    [Fact]
    public async Task LossToleranceBelowTheSourceDrawdownAtPlannedCapital_Blocks_AndEqualToIt_DoesNot()
    {
        await RecordAsync(Backtest());

        // 0.08 x 250,000 = 20,000, above a tolerance of 15,000 and equal to one of 20,000.
        var below = await CreateAsync(Request(plannedCapital: 250_000m, lossTolerance: 15_000m));
        var equal = await CreateAsync(Request(plannedCapital: 250_000m, lossTolerance: 20_000m));

        below.Readiness.Should().Be(Tokens.ReadinessBlocked);
        below.EvidenceReference.Should().BeNull();
        var finding = below.Findings.Single(item => item.Code == Tokens.FindingDrawdownExceedsTolerance);
        finding.Severity.Should().Be(Tokens.SeverityBlocking);
        finding.Summary.Should().Contain("20000").And.Contain("15000");
        equal.Findings.Should().NotContain(item => item.Code == Tokens.FindingDrawdownExceedsTolerance);
        equal.Readiness.Should().Be(Tokens.ReadinessCitable);
    }

    [Theory]
    [InlineData(null, 25_000, null)]
    [InlineData(" ", 25_000, null)]
    [InlineData("Warn", 25_000, Tokens.LossToleranceActionWarn)]
    [InlineData(" pause ", 25_000, Tokens.LossToleranceActionPause)]
    [InlineData("warn", null, Tokens.LossToleranceActionWarn)]
    public async Task ChoiceForAPassedTolerance_IsRetained_AndARevisionStatesItAgain(string? requested, int? tolerance, string? retained)
    {
        await RecordAsync(Backtest());

        var draft = await CreateAsync(Request(lossTolerance: tolerance) with { LossToleranceAction = requested });
        draft.Current.LossToleranceAction.Should().Be(retained);
        draft.Findings.Should().NotContain(finding => finding.Code == Tokens.FindingPauseCannotAct);

        var revised = (await _service.ReviseAsync(draft.DraftId, new ReviseStrategyDeploymentDraftRequest(
            1, "Pause instead.", draft.Current.Name, 250_000m, LossTolerance: 25_000m, LossToleranceAction: "pause"), Scope, Operator)).Draft!;
        revised.Current.LossToleranceAction.Should().Be(Tokens.LossToleranceActionPause);
        revised.Revisions[^1].LossToleranceAction.Should().Be(retained, "the earlier wording stays as it was approved or read");
    }

    [Theory]
    [InlineData("liquidate", 25_000)]
    [InlineData("pause", null)]
    public async Task ChoiceThatIsUnknown_OrHasNoToleranceToActOn_IsRefused(string action, int? tolerance)
    {
        await RecordAsync(Backtest());

        var result = await _service.CreateAsync(Request(lossTolerance: tolerance) with { LossToleranceAction = action }, Scope, Operator);

        result.Outcome.Should().Be(StrategyDeploymentDraftOutcome.Invalid);
        result.Errors.Should().ContainSingle();
    }

    [Fact]
    public async Task PauseForAPaperRunOnAFundAccount_SaysBeforehandThatItCannotAct()
    {
        await RecordAsync(Backtest() with { FundAccountId = Account });

        var draft = await CreateAsync(Request(fundAccountId: Account) with { LossToleranceAction = "pause" });

        draft.Findings.Should().ContainSingle(finding => finding.Code == Tokens.FindingPauseCannotAct)
            .Which.Severity.Should().Be(Tokens.SeverityReview);
    }

    [Fact]
    public async Task CapitalAboveTheSourceRun_IsForReview_NotBlocking_AndNoToleranceIsNotReadAsZero()
    {
        await RecordAsync(Backtest());

        var draft = await CreateAsync(Request(plannedCapital: 2_500_000m, lossTolerance: null));

        draft.Capital.CapitalRatio.Should().Be(2.5m);
        draft.Capital.DrawdownAtPlannedCapital.Should().Be(200_000m);
        draft.Capital.LossTolerance.Should().BeNull();
        draft.Findings.Single(item => item.Code == Tokens.FindingCapitalAboveSource).Severity.Should().Be(Tokens.SeverityReview);
        draft.Findings.Single(item => item.Code == Tokens.FindingNoLossTolerance).Severity.Should().Be(Tokens.SeverityInformation);
        draft.Findings.Should().NotContain(item => item.Code == Tokens.FindingDrawdownExceedsTolerance);
        draft.Readiness.Should().Be(Tokens.ReadinessCitable);
    }

    [Fact]
    public async Task ParameterTheSourceRunDidNotUse_Blocks_BecauseAPromotionCopiesTheSourceParameters()
    {
        await RecordAsync(Backtest());

        var draft = await CreateAsync(Request(overrides: new Dictionary<string, string>
        {
            ["lookback"] = "20",     // the source run's own value
            ["threshold"] = "2.0",   // the source run used 1.5
            ["stopLoss"] = "0.05"    // not a parameter of the source run
        }));

        draft.Parameters.Should().BeEquivalentTo(
        [
            new StrategyDeploymentDraftParameterDto("lookback", "20", "20", true),
            new StrategyDeploymentDraftParameterDto("stopLoss", null, "0.05", false),
            new StrategyDeploymentDraftParameterDto("threshold", "1.5", "2.0", false)
        ], options => options.WithStrictOrdering());
        draft.Findings.Single(item => item.Code == Tokens.FindingParameterNotResearched).Severity.Should().Be(Tokens.SeverityBlocking);
        draft.Findings.Single(item => item.Code == Tokens.FindingParameterUnknown).Severity.Should().Be(Tokens.SeverityBlocking);
        draft.Readiness.Should().Be(Tokens.ReadinessBlocked);
    }

    [Fact]
    public async Task FundAccountOtherThanTheSourceRuns_Blocks_AndAnUnstatedAccountIsCarried()
    {
        await RecordAsync(Backtest() with { FundAccountId = Account });

        var other = await CreateAsync(Request(fundAccountId: OtherAccount));
        var unstated = await CreateAsync(Request(fundAccountId: null));
        var same = await CreateAsync(Request(fundAccountId: Account));

        other.Findings.Single(item => item.Code == Tokens.FindingAccountDiffers).Severity.Should().Be(Tokens.SeverityBlocking);
        other.Readiness.Should().Be(Tokens.ReadinessBlocked);
        unstated.Findings.Single(item => item.Code == Tokens.FindingAccountCarried).Summary.Should().Contain(Account.ToString());
        unstated.Readiness.Should().Be(Tokens.ReadinessCitable);
        same.Findings.Should().NotContain(item => item.Code == Tokens.FindingAccountDiffers || item.Code == Tokens.FindingAccountCarried);
    }

    [Fact]
    public async Task OpenDraftsOnTheSameAccount_AreSummed_AndNothingIsReserved()
    {
        await RecordAsync(Backtest() with { FundAccountId = Account });
        await RecordAsync(Backtest("bt-2") with { FundAccountId = Account });
        await RecordAsync(Backtest("bt-3") with { FundAccountId = Account });

        var first = await CreateAsync(Request(plannedCapital: 250_000m, fundAccountId: Account));
        await CreateAsync(Request(plannedCapital: 400_000m, fundAccountId: Account, sourceRunId: "bt-2"));
        var withdrawn = await CreateAsync(Request(plannedCapital: 900_000m, fundAccountId: Account, sourceRunId: "bt-3"));
        await _service.WithdrawAsync(withdrawn.DraftId, new("Superseded"), Scope, Operator);

        var read = await _service.GetAsync(first.DraftId, Scope);

        // The other open draft plans 400,000; the withdrawn 900,000 is not counted.
        read!.Capital.OtherOpenDrafts.Should().Be(1);
        read.Capital.OtherOpenDraftsCapital.Should().Be(400_000m);
        read.Findings.Single(item => item.Code == Tokens.FindingCompetingDrafts).Severity.Should().Be(Tokens.SeverityReview);
        read.Readiness.Should().Be(Tokens.ReadinessCitable);
    }

    [Fact]
    public async Task SourceRunChangedAfterDrafting_Blocks_UntilARevisionBindsToItAgain()
    {
        var run = await RecordAsync(Backtest());
        var draft = await CreateAsync(Request());

        await RecordAsync(run with { ParameterSet = Parameters(threshold: "1.75") });
        var stale = await _service.GetAsync(draft.DraftId, Scope);

        stale!.Readiness.Should().Be(Tokens.ReadinessBlocked);
        stale.Findings.Single(item => item.Code == Tokens.FindingSourceChanged).Summary.Should().Contain("parameters");

        _time.Advance(TimeSpan.FromHours(1));
        var revised = await _service.ReviseAsync(
            draft.DraftId, Revise(1, "Read the run again after its parameters were corrected"), Scope, "operator-2");

        revised.Outcome.Should().Be(StrategyDeploymentDraftOutcome.Ok);
        revised.Draft!.Current.Revision.Should().Be(2);
        revised.Draft.Current.RevisedBy.Should().Be("operator-2");
        revised.Draft.Current.Reason.Should().Be("Read the run again after its parameters were corrected");
        revised.Draft.Findings.Should().NotContain(item => item.Code == Tokens.FindingSourceChanged);
        revised.Draft.Readiness.Should().Be(Tokens.ReadinessCitable);
        revised.Draft.EvidenceReference.Should().EndWith("@2");
        // The first wording is kept, latest first, with what it was bound to.
        revised.Draft.Revisions.Select(revision => revision.Revision).Should().Equal(2, 1);
        revised.Draft.Revisions[1].SourceParameterDigest.Should().NotBe(revised.Draft.Current.SourceParameterDigest);
        revised.Draft.CreatedBy.Should().Be(Operator);
    }

    [Fact]
    public async Task Revision_NeedsTheRevisionTheCallerRead_AndAReason()
    {
        await RecordAsync(Backtest());
        var draft = await CreateAsync(Request());
        await _service.ReviseAsync(draft.DraftId, Revise(1, "Lower capital", plannedCapital: 200_000m), Scope, Operator);

        var stale = await _service.ReviseAsync(draft.DraftId, Revise(1, "Second writer"), Scope, "operator-2");
        var noReason = await _service.ReviseAsync(draft.DraftId, Revise(2, " "), Scope, Operator);

        stale.Outcome.Should().Be(StrategyDeploymentDraftOutcome.Conflict);
        stale.Errors.Single().Should().Contain("revision 2");
        noReason.Outcome.Should().Be(StrategyDeploymentDraftOutcome.Invalid);
        (await _service.GetAsync(draft.DraftId, Scope))!.Current.PlannedCapital.Should().Be(200_000m);
    }

    [Fact]
    public async Task Withdrawal_KeepsTheWordings_CannotBeRevised_AndChangesNoRun()
    {
        await RecordAsync(Backtest());
        var draft = await CreateAsync(Request());

        var withdrawn = await _service.WithdrawAsync(draft.DraftId, new("The account was closed"), Scope, "operator-2");
        var again = await _service.WithdrawAsync(draft.DraftId, new("Twice"), Scope, Operator);
        var revise = await _service.ReviseAsync(draft.DraftId, Revise(1, "Too late"), Scope, Operator);

        withdrawn.Draft!.Status.Should().Be(Tokens.StatusWithdrawn);
        withdrawn.Draft.Readiness.Should().Be(Tokens.ReadinessWithdrawn);
        withdrawn.Draft.EvidenceReference.Should().BeNull();
        withdrawn.Draft.WithdrawnBy.Should().Be("operator-2");
        withdrawn.Draft.WithdrawalReason.Should().Be("The account was closed");
        withdrawn.Draft.Revisions.Should().HaveCount(1);
        again.Outcome.Should().Be(StrategyDeploymentDraftOutcome.Conflict);
        revise.Outcome.Should().Be(StrategyDeploymentDraftOutcome.Conflict);
        (await RunIdsAsync()).Should().Equal("bt-1");
    }

    [Fact]
    public async Task ImportedSummaryBacktest_HasNoMeasuredDrawdown_SoATolerance_IsNotReadAgainstZero()
    {
        await RecordAsync(Fixture.Run(
            "bt-1", RunType.Backtest, new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31), totalReturn: 0.131m, maxDrawdown: 0m,
            leanImport: new ImportedMetricCoverage(StartingCapital: true, TotalReturn: true, SharpeRatio: false)) with
        {
            ParameterSet = Parameters()
        });

        var draft = await CreateAsync(Request(lossTolerance: 1_000m));

        draft.Capital.SourceMaxDrawdownFraction.Should().BeNull();
        draft.Capital.DrawdownAtPlannedCapital.Should().BeNull();
        draft.Findings.Single(item => item.Code == Tokens.FindingDrawdownUnavailable).Severity.Should().Be(Tokens.SeverityReview);
        draft.Findings.Should().NotContain(item => item.Code == Tokens.FindingDrawdownExceedsTolerance);
    }

    [Fact]
    public async Task InvalidDrafts_RetainNothing()
    {
        await RecordAsync(Backtest());
        await RecordAsync(Fixture.Paper(runId: "live-1") with { RunType = RunType.Live });

        var results = new[]
        {
            await _service.CreateAsync(Request(plannedCapital: null), Scope, Operator),
            await _service.CreateAsync(Request(plannedCapital: 0m), Scope, Operator),
            await _service.CreateAsync(Request(plannedCapital: 100_000m, lossTolerance: 100_001m), Scope, Operator),
            await _service.CreateAsync(Request(lossTolerance: -1m), Scope, Operator),
            await _service.CreateAsync(Request() with { Currency = "dollars" }, Scope, Operator),
            await _service.CreateAsync(Request() with { Name = " " }, Scope, Operator),
            await _service.CreateAsync(Request(sourceRunId: "missing"), Scope, Operator),
            await _service.CreateAsync(Request(sourceRunId: "live-1"), Scope, Operator),
            await _service.CreateAsync(Request(overrides: new Dictionary<string, string> { ["workstationTenantId"] = "tenant-b" }), Scope, Operator),
            // The run exists, and not for this tenant.
            await _service.CreateAsync(Request(), OtherScope, Operator)
        };

        results.Should().OnlyContain(result => result.Outcome == StrategyDeploymentDraftOutcome.Invalid && result.Errors.Count > 0);
        (await _service.ListAsync(Scope)).Drafts.Should().BeEmpty();
        Directory.Exists(Path.Combine(_root, "strategies", "deployment-drafts")).Should().BeFalse();
    }

    [Fact]
    public async Task DraftsOfAnotherTenant_AreNotVisible()
    {
        await RecordAsync(Backtest());
        var draft = await CreateAsync(Request());

        (await _service.GetAsync(draft.DraftId, OtherScope)).Should().BeNull();
        (await _service.ListAsync(OtherScope)).Drafts.Should().BeEmpty();
        (await _service.ReviseAsync(draft.DraftId, Revise(1, "Not mine"), OtherScope, Operator)).Outcome
            .Should().Be(StrategyDeploymentDraftOutcome.NotFound);
        (await _service.WithdrawAsync(draft.DraftId, new("Not mine"), OtherScope, Operator)).Outcome
            .Should().Be(StrategyDeploymentDraftOutcome.NotFound);
        (await _service.GetForRunAsync("bt-1", OtherScope)).Should().BeNull();
        (await _service.ListAsync(Scope)).Drafts.Should().ContainSingle().Which.DraftId.Should().Be(draft.DraftId);
    }

    [Fact]
    public async Task DamagedStore_BlocksTheDraft_AndRefusesItsCitation()
    {
        var run = await RecordAsync(Backtest());
        var draft = await CreateAsync(Request());
        await File.AppendAllTextAsync(
            Path.Combine(_root, "strategies", "deployment-drafts", "deployment-drafts.jsonl"), "{\"draftId\":\"dd-lost\"\n");

        var read = await _service.GetAsync(draft.DraftId, Scope);
        var citation = await _service.VerifyCitationAsync(run, RunType.Paper, Scope, $"{draft.DraftId}@1");

        read!.UnreadableRecords.Should().Be(1);
        read.Findings.Single(item => item.Code == Tokens.FindingStoreDamaged).Severity.Should().Be(Tokens.SeverityBlocking);
        read.Readiness.Should().Be(Tokens.ReadinessBlocked);
        citation.Should().Contain("cannot be verified");
    }

    [Fact]
    public async Task GateThatRefusesTheSourceRun_IsShownSeparately_FromTheDraftsOwnFindings()
    {
        await RecordAsync(Backtest());
        var withGate = new StrategyDeploymentDraftService(
            _runs, _store, _promotionRecords,
            (_, _, _) => Task.FromResult<DeploymentDraftGateReading?>(
                new DeploymentDraftGateReading(false, "Sharpe below threshold.", ["Sharpe ratio 0.00 is below 0.50."])),
            _time);

        var created = await withGate.CreateAsync(Request(), Scope, Operator);

        created.Draft!.Readiness.Should().Be(Tokens.ReadinessGateBlocked);
        created.Draft.Gate.Should().BeEquivalentTo(
            new StrategyDeploymentDraftGateDto(true, false, "Sharpe below threshold.", ["Sharpe ratio 0.00 is below 0.50."]));
        created.Draft.Findings.Single(item => item.Code == Tokens.FindingGateRefuses).Severity.Should().Be(Tokens.SeverityReview);
        created.Draft.Findings.Should().NotContain(item => item.Severity == Tokens.SeverityBlocking);
    }

    [Fact]
    public async Task Citation_IsRefused_UnlessItNamesTheLatestRevisionOfAnOpenUnblockedDraftForThisRunAndTarget()
    {
        var run = await RecordAsync(Backtest());
        var other = await RecordAsync(Backtest("bt-2"));
        var draft = await CreateAsync(Request());
        var blocked = await CreateAsync(Request(plannedCapital: 250_000m, lossTolerance: 15_000m));
        await _service.ReviseAsync(draft.DraftId, Revise(1, "Lower capital", plannedCapital: 200_000m), Scope, Operator);

        (await _service.VerifyCitationAsync(run, RunType.Paper, Scope, $"{draft.DraftId}@2")).Should().BeNull();
        // An unscoped caller reads within the run's own retained tenant and company.
        (await _service.VerifyCitationAsync(run, RunType.Paper, null, $"deployment-draft/{draft.DraftId}@2")).Should().BeNull();
        (await _service.VerifyCitationAsync(run, RunType.Paper, Scope, $"{draft.DraftId}@1")).Should().Contain("latest revision is 2");
        (await _service.VerifyCitationAsync(run, RunType.Paper, Scope, draft.DraftId)).Should().Contain("{draftId}@{revision}");
        (await _service.VerifyCitationAsync(run, RunType.Paper, Scope, "dd-0000000000000000@1")).Should().Contain("not retained");
        (await _service.VerifyCitationAsync(other, RunType.Paper, Scope, $"{draft.DraftId}@2")).Should().Contain("written for run bt-1");
        (await _service.VerifyCitationAsync(run, RunType.Live, Scope, $"{draft.DraftId}@2")).Should().Contain("paper deployment");
        (await _service.VerifyCitationAsync(run, RunType.Paper, OtherScope, $"{draft.DraftId}@2")).Should().Contain("not retained");
        (await _service.VerifyCitationAsync(run, RunType.Paper, Scope, $"{blocked.DraftId}@1")).Should().Contain("is blocked");

        await _service.WithdrawAsync(draft.DraftId, new("Not going ahead"), Scope, Operator);
        (await _service.VerifyCitationAsync(run, RunType.Paper, Scope, $"{draft.DraftId}@2")).Should().Contain("withdrawn");
    }

    [Fact]
    public async Task Promotion_ThatCitesADraft_IsRefusedWhenTheCitationDoesNotStand_AndCreatesNoRun()
    {
        var run = await RecordAsync(Promotable(Backtest()));
        var draft = await CreateAsync(Request(plannedCapital: 250_000m, lossTolerance: 15_000m));
        var promotions = Promotions(_service);

        var blocked = await ApproveAsync(promotions, run, $"DEPLOYMENT_DRAFT:deployment-draft/{draft.DraftId}@1");
        var lookalike = await ApproveAsync(promotions, run, $"NOTES:see deployment-draft/{draft.DraftId}@1");
        var unprefixed = await ApproveAsync(promotions, run, $"DEPLOYMENT_DRAFT:{draft.DraftId}@1");
        var unreadableHost = await ApproveAsync(Promotions(drafts: null), run, $"DEPLOYMENT_DRAFT:deployment-draft/{draft.DraftId}@1");

        blocked.Success.Should().BeFalse();
        blocked.Reason.Should().Contain("is blocked").And.Contain("15000");
        lookalike.Success.Should().BeFalse();
        lookalike.Reason.Should().Contain("must be cited as DEPLOYMENT_DRAFT:deployment-draft/");
        unprefixed.Success.Should().BeFalse();
        unprefixed.Reason.Should().Contain("must start with deployment-draft/");
        unreadableHost.Success.Should().BeFalse();
        unreadableHost.Reason.Should().Contain("cannot be read in this host");
        (await RunIdsAsync()).Should().Equal("bt-1");
        (await _promotionRecords.LoadAllAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Promotion_ThatCitesAStandingDraft_IsRetainedWithIt_AndTheTargetRunReadsTheWordingItWasApprovedUnder()
    {
        var run = await RecordAsync(Promotable(Backtest()));
        var draft = await CreateAsync(Request(plannedCapital: 250_000m, lossTolerance: 25_000m));
        var promotions = Promotions(_service);

        // Citing a draft is optional: without one the approval is what it was before.
        var decision = await ApproveAsync(promotions, run, draft.EvidenceReference!);

        decision.Success.Should().BeTrue(decision.Reason);
        var record = (await _promotionRecords.LoadAllAsync()).Single();
        record.EvidenceReferences.Should().Contain(draft.EvidenceReference);
        var target = await _runs.GetRunByIdAsync(decision.NewRunId!);
        target!.RunType.Should().Be(RunType.Paper);
        // The promotion copies the source run. The draft's capital changes nothing about the target.
        target.ParameterSet.Should().BeEquivalentTo(run.ParameterSet);
        target.FundAccountId.Should().Be(run.FundAccountId);

        var approved = await _service.GetAsync(draft.DraftId, Scope);
        approved!.Readiness.Should().Be(Tokens.ReadinessApproved);
        approved.EvidenceReference.Should().BeNull("one decision is retained per source run and target");
        approved.Approval.Should().BeEquivalentTo(new StrategyDeploymentDraftApprovalDto(
            record.PromotionId, decision.NewRunId, CitedRevision: 1, "approver-1", record.PromotedAt, RevisedSinceApproval: false));

        // Revising after approval keeps the approved wording and says the later one was not approved.
        await _service.ReviseAsync(draft.DraftId, Revise(1, "Raise capital next quarter", plannedCapital: 500_000m), Scope, Operator);
        var revised = await _service.GetAsync(draft.DraftId, Scope);
        var forTarget = await _service.GetForRunAsync(decision.NewRunId!, Scope);
        var forSource = await _service.GetForRunAsync(run.RunId, Scope);

        revised!.Approval!.RevisedSinceApproval.Should().BeTrue();
        revised.Findings.Select(item => item.Code).Should().Contain(Tokens.FindingRevisedAfterApproval);
        forTarget!.ApprovedUnder.Should().NotBeNull();
        forTarget.ApprovedUnder!.DraftId.Should().Be(draft.DraftId);
        forTarget.ApprovedUnder.PromotionId.Should().Be(record.PromotionId);
        forTarget.ApprovedUnder.CitedRevision.Should().Be(1);
        forTarget.ApprovedUnder.LatestRevision.Should().Be(2);
        forTarget.ApprovedUnder.RevisedSinceApproval.Should().BeTrue();
        forTarget.ApprovedUnder.Revision!.PlannedCapital.Should().Be(250_000m);
        forSource!.ApprovedUnder.Should().BeNull();
        forSource.DraftsFromThisRun.Should().ContainSingle().Which.PlannedCapital.Should().Be(500_000m);
    }

    [Fact]
    public async Task RunPromotedWithoutADraft_SaysSo()
    {
        var run = await RecordAsync(Promotable(Backtest()));
        var decision = await ApproveAsync(Promotions(_service), run, draftReference: null);

        var forTarget = await _service.GetForRunAsync(decision.NewRunId!, Scope);

        decision.Success.Should().BeTrue(decision.Reason);
        forTarget!.ApprovedUnder.Should().BeNull();
        forTarget.Notes.Should().ContainSingle().Which.Should().Contain("cited no deployment draft");
    }

    [Fact]
    public async Task Store_ReloadsWhatWasRetained()
    {
        await RecordAsync(Backtest());
        var draft = await CreateAsync(Request(overrides: new Dictionary<string, string> { ["lookback"] = "20" }));
        await _service.ReviseAsync(draft.DraftId, Revise(1, "Lower capital", plannedCapital: 200_000m), Scope, Operator);

        var reloaded = new StrategyDeploymentDraftService(_runs, new JsonlStrategyDeploymentDraftStore(_root), _promotionRecords, null, _time);
        var read = await reloaded.GetAsync(draft.DraftId, Scope);

        read!.Revisions.Select(revision => revision.PlannedCapital).Should().Equal(200_000m, 250_000m);
        read.Revisions[1].ParameterOverrides.Should().Equal(new Dictionary<string, string> { ["lookback"] = "20" });
        read.Current.Currency.Should().Be("USD");
    }

    private static CreateStrategyDeploymentDraftRequest Request(
        decimal? plannedCapital = 250_000m,
        decimal? lossTolerance = 25_000m,
        Guid? fundAccountId = null,
        IReadOnlyDictionary<string, string>? overrides = null,
        string sourceRunId = "bt-1") => new(
        SourceRunId: sourceRunId,
        Name: "Mean reversion paper sleeve",
        PlannedCapital: plannedCapital,
        Currency: "usd",
        LossTolerance: lossTolerance,
        FundAccountId: fundAccountId,
        FeedReference: "alpaca-iex",
        EvaluationSchedule: "Daily at the close",
        ParameterOverrides: overrides,
        Notes: "Synthetic test draft");

    private static ReviseStrategyDeploymentDraftRequest Revise(int expectedRevision, string reason, decimal plannedCapital = 250_000m) => new(
        expectedRevision, reason, "Mean reversion paper sleeve", plannedCapital, "USD", LossTolerance: 25_000m);

    private static Dictionary<string, string> Parameters(string threshold = "1.5") => new()
    {
        ["workstationTenantId"] = "tenant-a",
        ["workstationCompanyId"] = "company-a",
        ["lookback"] = "20",
        ["threshold"] = threshold
    };

    // 1,000,000 starting capital, largest drawdown 0.08 of equity, parameters lookback=20 and threshold=1.5.
    private static StrategyRunEntry Backtest(string runId = "bt-1") =>
        Fixture.Research(runId) with { ParameterSet = Parameters() };

    // The comparison fixture carries no risk-adjusted figures or retained evidence; the promotion policy needs both.
    internal static StrategyRunEntry Promotable(StrategyRunEntry run)
    {
        var passing = run.AsTestedRevision() with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            Metrics = run.Metrics! with { Metrics = run.Metrics.Metrics with { SharpeRatio = 1.5d } },
            RetainedEvidenceReferences = [VaultReference]
        };
        return passing with
        {
            InputHashSha256 = StrategyRunEntry.ComputeEvidenceBoundInputHash(
                passing.StrategyId, passing.StrategyName, passing.RunType, passing.DatasetReference, passing.FeedReference,
                passing.Engine, passing.ParameterSet, passing.ParentRunId, passing.PortfolioId, passing.LedgerReference,
                passing.AuditReference, passing.FundProfileId, passing.OperatorAcceptanceCriteria,
                passing.RetainedEvidenceReferences, passing.AccountingRecordReferences, passing.ApprovalReferences,
                passing.PaperValidationReferences, passing.GovernedReportReferences)
        };
    }

    private PromotionService Promotions(StrategyDeploymentDraftService? drafts) => new(
        _runs, new BacktestToLivePromoter(), _promotionRecords, NullLogger<PromotionService>.Instance, deploymentDrafts: drafts);

    internal static Task<PromotionDecisionResult> ApproveAsync(PromotionService promotions, StrategyRunEntry run, string? draftReference) =>
        promotions.ApproveAsync(new PromotionApprovalRequest(
            run.RunId,
            ApprovedBy: "approver-1",
            ApprovalReason: "Synthetic paper approval",
            ApprovalChecklist: PromotionApprovalChecklist.CreateRequiredFor(RunType.Paper),
            EvidenceReferences: PromotionApprovalChecklist.CreateRequiredFor(RunType.Paper)
                .Select(static item => $"{item}:{VaultReference}")
                .Concat(draftReference is null ? [] : [draftReference])
                .ToArray()), Scope);

    private async Task<StrategyRunEntry> RecordAsync(StrategyRunEntry run)
    {
        await _runs.RecordRunAsync(run);
        return run;
    }

    private async Task<StrategyDeploymentDraftDto> CreateAsync(CreateStrategyDeploymentDraftRequest request)
    {
        var result = await _service.CreateAsync(request, Scope, Operator);
        result.Outcome.Should().Be(StrategyDeploymentDraftOutcome.Ok, string.Join(" ", result.Errors));
        return result.Draft!;
    }

    private async Task<string[]> RunIdsAsync()
    {
        var ids = new List<string>();
        await foreach (var run in _runs.GetAllRunsAsync())
            ids.Add(run.RunId);
        return [.. ids.Order(StringComparer.Ordinal)];
    }
}
