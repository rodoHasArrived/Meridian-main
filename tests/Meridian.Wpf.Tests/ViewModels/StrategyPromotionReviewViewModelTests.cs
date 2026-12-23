#if WINDOWS
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Wpf.Models;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class StrategyPromotionReviewViewModelTests
{
    private const string Evidence = "evidence://evidence-vault/ev-0123456789abcdef01234567";
    private const string OtherEvidence = "evidence://evidence-vault/ev-89abcdef0123456789abcdef";

    private static readonly PromotionDisclosure Warning = new(
        "DATA_QUALITY:1a2b", PromotionDisclosureCodes.DataQuality, PromotionDisclosureSeverity.Warning,
        "Some fills used questionable market data", "3 fills used gap-filled bars.", RequiresAcknowledgement: true);

    [Fact]
    public async Task Review_StartsUnansweredAndApprovesOnlyWhenComplete()
    {
        var client = new StubClient(Eligible() with { Disclosures = [Warning] });
        var review = new StrategyPromotionReviewViewModel(client);
        string? opened = null;
        review.Approved += (_, runId) => opened = runId;

        await review.OpenAsync("run-1", "Gamma Rotation");

        review.IsOpen.Should().BeTrue();
        review.ShowForm.Should().BeTrue();
        review.Items.Should().HaveCount(2).And.OnlyContain(item => !item.IsConfirmed);
        review.ApproveDisabledReason.Should().Contain(Warning.Title);

        review.Disclosures[0].IsAcknowledged = true;
        review.ApproveDisabledReason.Should().StartWith("Confirm ");
        foreach (var item in review.Items)
            item.IsConfirmed = true;
        review.Items[1].Note = " Limits match. ";
        review.ApproveDisabledReason.Should().StartWith("Write why");
        review.ApproveCommand.CanExecute(null).Should().BeFalse();
        review.Rationale = " Holds up out of sample. ";
        review.ApproveCommand.CanExecute(null).Should().BeTrue();

        await review.ApproveCommand.ExecuteAsync(null);

        var request = client.Requests.Should().ContainSingle().Subject;
        request.ApprovalReason.Should().Be("Holds up out of sample.");
        request.ApprovedBy.Should().BeNull("the server names the signed-in approver");
        request.EvidenceReferences.Should().Equal($"RUN_LINEAGE_REVIEWED:{Evidence}", $"RISK_CONTROLS_REVIEWED:{Evidence}");
        request.ChecklistReviews![1].Should().Be(new PromotionChecklistReview("RISK_CONTROLS_REVIEWED", Evidence, "Limits match."));
        request.AcknowledgedDisclosures.Should().Equal(Warning.Id);
        opened.Should().Be("paper-1");
        review.IsOpen.Should().BeFalse();
    }

    [Fact]
    public async Task Review_WithSeveralDocuments_RequiresAChoicePerItem()
    {
        var review = new StrategyPromotionReviewViewModel(
            new StubClient(Eligible() with { CitableEvidenceReferences = [Evidence, OtherEvidence] }));
        await review.OpenAsync("run-1", "Gamma Rotation");
        foreach (var item in review.Items)
            item.IsConfirmed = true;
        review.Rationale = "Reviewed.";

        review.ApproveDisabledReason.Should().StartWith("Choose the evidence");
        review.Items[0].EvidenceReference = Evidence;
        review.Items[1].EvidenceReference = OtherEvidence;

        review.ApproveDisabledReason.Should().BeEmpty();
        review.BuildRequest("run-1").EvidenceReferences.Should().Equal(
            $"RUN_LINEAGE_REVIEWED:{Evidence}", $"RISK_CONTROLS_REVIEWED:{OtherEvidence}");
    }

    [Fact]
    public async Task MissingEvidence_IsShownAtEvaluationWithAWayToTheEvidence()
    {
        var review = new StrategyPromotionReviewViewModel(new StubClient(Eligible() with
        {
            CitableEvidenceReferences = [],
            ApprovalBlockers = [new(PromotionApprovalBlockerCodes.EvidenceReferenceMissing, "This run recorded no Evidence Vault reference.")]
        }));
        string? requested = null;
        review.EvidenceRequested += (_, runId) => requested = runId;

        await review.OpenAsync("run-1", "Gamma Rotation");

        review.Blockers.Should().Equal("This run recorded no Evidence Vault reference.");
        review.ShowForm.Should().BeFalse();
        review.NeedsEvidence.Should().BeTrue();
        review.OpenEvidenceCommand.Execute(null);
        requested.Should().Be("run-1");
    }

    [Fact]
    public async Task Refusal_ShowsTheServersReasonAndKeepsTheReview()
    {
        var client = new StubClient(Eligible()) { Decision = new(null, "Walk-forward evidence is stale.") };
        var review = await CompletedReviewAsync(client);

        await review.ApproveCommand.ExecuteAsync(null);

        review.IsOpen.Should().BeTrue();
        review.ErrorText.Should().Be("Walk-forward evidence is stale.");
        review.Rationale.Should().Be("Reviewed.");
        review.ApproveCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task UnconfirmedApproval_CannotBeSentAgainWithoutEvaluating()
    {
        var client = new StubClient(Eligible()) { Decision = new(null, "Not confirmed.", Unconfirmed: true) };
        var review = await CompletedReviewAsync(client);

        await review.ApproveCommand.ExecuteAsync(null);

        review.ErrorText.Should().Be("Not confirmed.");
        review.ShowForm.Should().BeFalse();
        review.ApproveCommand.CanExecute(null).Should().BeFalse();
        review.EvaluateCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task LateEvaluation_ForAReplacedRun_IsDiscarded()
    {
        var first = new TaskCompletionSource<StrategyPromotionEvaluationResponse>();
        var client = new StubClient(Eligible() with { RunId = "run-2", Reason = "Second." });
        client.Pending["run-1"] = first.Task;
        var review = new StrategyPromotionReviewViewModel(client);

        var opening = review.OpenAsync("run-1", "First");
        await review.OpenAsync("run-2", "Second");
        first.SetResult(new(Eligible() with { Reason = "First." }, null));
        await opening;

        review.RunId.Should().Be("run-2");
        review.StatusText.Should().Be("Second.");
        review.IsEvaluating.Should().BeFalse();
    }

    [Fact]
    public async Task PendingApproval_CannotBeClosedOrReplaced()
    {
        var pending = new TaskCompletionSource<StrategyPromotionDecisionResponse>();
        var client = new StubClient(Eligible()) { PendingDecision = pending.Task };
        var review = await CompletedReviewAsync(client);

        var approving = review.ApproveCommand.ExecuteAsync(null);
        review.CloseCommand.CanExecute(null).Should().BeFalse();
        review.CanEdit.Should().BeFalse();
        await review.OpenAsync("run-2", "Other");
        review.RunId.Should().Be("run-1");
        review.ApproveCommand.CanExecute(null).Should().BeFalse();

        pending.SetResult(new(new PromotionDecisionResult(true, "p-1", "paper-1", "Promoted."), null));
        await approving;
        client.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ShellNavigatesToTheApprovedRunAndToRunEvidence()
    {
        var review = await CompletedReviewAsync(new StubClient(Eligible()));
        var shell = new StrategyWorkspaceShellViewModel(null, review);
        var requests = new List<StrategyWorkspaceShellActionRequest>();
        shell.ActionRequested += (_, request) => requests.Add(request);

        review.OpenEvidenceCommand.Execute(null);
        await review.ApproveCommand.ExecuteAsync(null);

        requests.Select(request => request.PageTag).Should().Equal("EvidenceWorkbench:strategy-run/run-1", "TradingShell");
        requests[1].Parameter.Should().Be("paper-1");
    }

    private static async Task<StrategyPromotionReviewViewModel> CompletedReviewAsync(StubClient client)
    {
        var review = new StrategyPromotionReviewViewModel(client);
        await review.OpenAsync("run-1", "Gamma Rotation");
        foreach (var item in review.Items)
            item.IsConfirmed = true;
        review.Rationale = "Reviewed.";
        return review;
    }

    private static PromotionEvaluationResult Eligible() =>
        new("run-1", "strategy-1", "Gamma Rotation", RunType.Backtest, RunType.Paper, true, 1.2, 0.05m, 0.1m, "Eligible.")
        {
            ChecklistItems = ["RUN_LINEAGE_REVIEWED", "RISK_CONTROLS_REVIEWED"],
            CitableEvidenceReferences = [Evidence]
        };

    private sealed class StubClient(PromotionEvaluationResult evaluation) : IStrategyPromotionApiClient
    {
        public Dictionary<string, Task<StrategyPromotionEvaluationResponse>> Pending { get; } = [];
        public List<PromotionApprovalRequest> Requests { get; } = [];
        public Task<StrategyPromotionDecisionResponse>? PendingDecision { get; init; }
        public StrategyPromotionDecisionResponse Decision { get; init; } =
            new(new PromotionDecisionResult(true, "p-1", "paper-1", "Promoted."), null);

        public Task<StrategyPromotionEvaluationResponse> EvaluateAsync(string runId, CancellationToken ct = default)
            => Pending.TryGetValue(runId, out var pending)
                ? pending
                : Task.FromResult(new StrategyPromotionEvaluationResponse(evaluation, null));

        public Task<StrategyPromotionDecisionResponse> ApproveAsync(PromotionApprovalRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return PendingDecision ?? Task.FromResult(Decision);
        }
    }
}
#endif
