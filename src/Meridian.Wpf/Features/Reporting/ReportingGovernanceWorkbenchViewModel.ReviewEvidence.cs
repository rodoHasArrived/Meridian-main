using System.Globalization;
using Meridian.Contracts.Api;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Reporting;
using Meridian.Reporting;

namespace Meridian.Wpf.Features.Reporting;

public sealed record ReportingGovernedReviewChangeRow(
    string Key,
    string Previous,
    string Current);

public sealed record ReportingGovernedReviewLineRow(
    string GridId,
    string RowKey,
    string Column,
    string State,
    string Prior,
    string Current,
    string Variance,
    string VariancePercent,
    string Materiality,
    string EvidenceIds);

public sealed partial class ReportingGovernanceWorkbenchViewModel
{
    private ReportingRunReview? _reportReview;
    private string? _reviewEvidenceError;

    public string ReviewEvidenceStatusText
    {
        get
        {
            if (CurrentRun is null)
                return "Load a governed run to inspect its report comparison.";
            if (_reviewEvidenceError is not null)
                return $"Review comparison unavailable: {_reviewEvidenceError} Reload the run or retry the review.";
            if (CurrentRun.Approval is { ReviewEvidence: null })
                return "This approval did not bind retained review evidence. There is no approved comparison to reopen.";
            if (_reportReview is null)
                return "No report comparison is loaded.";
            if (CurrentRun.Approval?.ReviewEvidence is { } binding)
                return $"Approved against the exact retained review of version {binding.ReviewedVersion} · {ShortHash(binding.ReviewId)}.";
            return $"Current comparison for run version {_reportReview.Version} · approval requires this exact version-bound review.";
        }
    }

    public string ReviewBasisText => _reportReview is null
        ? "Comparison basis unavailable."
        : $"Period {_reportReview.PeriodId} · currency {_reportReview.Currency ?? "unavailable"} · accounting basis {_reportReview.AccountingBasis ?? "unavailable"}";
    public string ReviewBaselineText => _reportReview is null
        ? "Comparison baseline unavailable."
        : _reportReview.BaselineRunId is { Length: > 0 } baseline
            ? $"Prior approved run {baseline} · version {_reportReview.BaselineVersion?.ToString(CultureInfo.InvariantCulture) ?? "unavailable"}"
            : "No prior approved comparable run was retained.";
    public string ReviewMaterialityText => _reportReview is null
        ? "Materiality was not assessed."
        : _reportReview.MaterialChangeCount is { } count
            ? $"{count} material line change(s) · {_reportReview.MaterialityOutcome}"
            : _reportReview.MaterialityOutcome == "MaterialException"
                ? "Material changes require review · assessment incomplete."
                : "Materiality was not assessed.";
    public string ReviewParameterChangesStatusText => ChangeCountText(_reportReview?.Parameters.Count, "parameter change");
    public string ReviewSourceChangesStatusText => ChangeCountText(_reportReview?.SourceChanges.Count, "certified dataset revision");
    public string ReviewLinesStatusText => _reportReview is null
        ? "Changed report lines are unavailable."
        : _reportReview.Lines.Count == 0
                ? _reportReview.BaselineRunId is null ? "No comparable prior run." : "No changed line amounts were returned."
                : $"{_reportReview.Lines.Count} changed report line(s).";
    public IReadOnlyList<string> ReviewUnavailableReasons => _reportReview?.UnavailableReasons ?? [];
    public IReadOnlyList<ReportingGovernedReviewChangeRow> ReviewParameterChanges =>
        _reportReview?.Parameters.Select(static change => new ReportingGovernedReviewChangeRow(
            change.Key,
            change.Previous ?? "Not present",
            change.Current ?? "Not present")).ToArray() ?? [];
    public IReadOnlyList<ReportingGovernedReviewChangeRow> ReviewSourceChanges =>
        _reportReview?.SourceChanges.Select(static change => new ReportingGovernedReviewChangeRow(
            change.Key,
            change.Previous ?? "Not present",
            change.Current ?? "Not present")).ToArray() ?? [];
    public IReadOnlyList<ReportingGovernedReviewLineRow> ReviewLines =>
        _reportReview?.Lines.Select(static line => new ReportingGovernedReviewLineRow(
            line.GridId,
            line.RowKey,
            line.Column,
            line.State,
            line.Previous ?? "Not present",
            line.Current ?? "Not present",
            line.Delta ?? "Not measurable",
            line.Percent is null ? "Not applicable" : $"{line.Percent}%",
            line.MaterialityOutcome,
            line.EvidenceIds.Count == 0 ? "No evidence ids retained." : string.Join(" · ", line.EvidenceIds)))
        .ToArray() ?? [];

    internal static string ApprovalReviewBindingText(ReportingGovernanceApprovalDto approval) => approval.ReviewEvidence is { } evidence
        ? $"approved against review {ShortHash(evidence.ReviewId)} of version {evidence.ReviewedVersion} ({evidence.MaterialityOutcome}; policy {evidence.MaterialityPolicy})"
        : "no review evidence bound to this approval";

    private Task RefreshReviewAsync(CancellationToken ct) =>
        ExecuteAsync(
            "Loading the version-bound report comparison…",
            async () =>
            {
                var run = RequireCurrentRun();
                await LoadReviewEvidenceCoreAsync(run, ct).ConfigureAwait(true);
                StatusText = ReviewEvidenceStatusText;
            });

    private async Task LoadReviewEvidenceCoreAsync(
        GovernedReportingRunDto run,
        CancellationToken ct)
    {
        var selectionRevision = _runSelectionRevision;
        _reportReview = null;
        _reviewEvidenceError = null;
        NotifyReviewEvidenceChanged();

        try
        {
            await ReadReviewEvidenceCoreAsync(run, selectionRevision, ct).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not StaleReportingSelectionException)
        {
            if (selectionRevision != _runSelectionRevision || CurrentRun?.RunId != run.RunId)
                throw new StaleReportingSelectionException();
            _reviewEvidenceError = ex.Message;
            NotifyReviewEvidenceChanged();
        }
    }

    private async Task ReadReviewEvidenceCoreAsync(
        GovernedReportingRunDto run,
        long selectionRevision,
        CancellationToken ct)
    {
        ReportingRunReview review;
        if (run.Approval is { } approval)
        {
            if (approval.ReviewEvidence is not { } binding)
            {
                NotifyReviewEvidenceChanged();
                return;
            }

            review = RequireData(
                await _apiClient.GetRetainedReviewAsync(run.RunId, binding.ReviewId, ct).ConfigureAwait(true),
                "Approved report review evidence");
            if (selectionRevision != _runSelectionRevision || CurrentRun?.RunId != run.RunId)
                return;
            if (!string.Equals(review.ReviewId, binding.ReviewId, StringComparison.Ordinal)
                || review.Version != binding.ReviewedVersion)
                throw new InvalidOperationException("The retained report review does not match the approval's review identity and version.");
        }
        else
        {
            review = RequireData(
                await _apiClient.GetCurrentReviewAsync(run.RunId, ct).ConfigureAwait(true),
                "Current report review");
            if (selectionRevision != _runSelectionRevision || CurrentRun?.RunId != run.RunId)
                return;
            if (review.Version != run.Version)
                throw new InvalidOperationException("The report comparison does not match the current governed run version.");
        }

        if (!string.Equals(review.RunId, run.RunId, StringComparison.Ordinal)
            || !Sha256Digest.IsCanonical(review.ReviewId)
            || !string.Equals(review.SnapshotHash, run.Snapshot.SnapshotHash, StringComparison.Ordinal)
            || review.Parameters is null
            || review.SourceChanges is null
            || review.Lines is null
            || review.UnavailableReasons is null)
            throw new InvalidOperationException("The report comparison does not match the selected run snapshot or is incomplete.");

        _reportReview = review;
        NotifyReviewEvidenceChanged();
    }

    private void NotifyReviewEvidenceChanged()
    {
        OnPropertyChanged(nameof(ReviewEvidenceStatusText));
        OnPropertyChanged(nameof(ReviewBasisText));
        OnPropertyChanged(nameof(ReviewBaselineText));
        OnPropertyChanged(nameof(ReviewMaterialityText));
        OnPropertyChanged(nameof(ReviewParameterChangesStatusText));
        OnPropertyChanged(nameof(ReviewSourceChangesStatusText));
        OnPropertyChanged(nameof(ReviewLinesStatusText));
        OnPropertyChanged(nameof(ReviewUnavailableReasons));
        OnPropertyChanged(nameof(ReviewParameterChanges));
        OnPropertyChanged(nameof(ReviewSourceChanges));
        OnPropertyChanged(nameof(ReviewLines));
        RefreshReviewCommand.NotifyCanExecuteChanged();
        ApproveCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ApproveTooltip));
    }

    private bool CanRefreshReview() =>
        !IsBusy
        && CurrentRun is not null
        && (CurrentRun.Approval is null || CurrentRun.Approval.ReviewEvidence is not null);

    private bool CanApprove() =>
        !IsBusy
        && IsRunActionAllowed(ApproveRunAction)
        && HasCurrentReviewForApproval
        && !string.IsNullOrWhiteSpace(ApprovalDecisionNote);

    private bool HasCurrentReviewForApproval =>
        CurrentRun?.Approval is null
        && _reportReview is { } review
        && CurrentRun is { } run
        && string.Equals(review.RunId, run.RunId, StringComparison.Ordinal)
        && review.Version == run.Version
        && string.Equals(review.SnapshotHash, run.Snapshot.SnapshotHash, StringComparison.Ordinal);
}
