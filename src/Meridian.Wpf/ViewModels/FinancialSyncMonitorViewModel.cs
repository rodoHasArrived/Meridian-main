using Meridian.Contracts.Api;
using Meridian.Contracts.Integrations;
using Meridian.Wpf.Services;

namespace Meridian.Wpf.ViewModels;

/// <summary>Operator controls are driven by the shared run projection. No local financial state or inferred write permissions.</summary>
public sealed class FinancialSyncMonitorViewModel : BindableBase
{
    private readonly IWorkstationFinancialSyncApiClient? _api;
    private const int PageSize = 10;
    private CancellationTokenSource? _pending;
    private int _offset;
    private bool _older;
    private FinancialConnectionSummary? _connection;
    private FinancialSyncRun? _run;
    private FinancialImportIssue? _issue;
    private string _reason = string.Empty;

    public FinancialSyncMonitorViewModel(IWorkstationFinancialSyncApiClient? api)
    {
        _api = api;
        ShowHistory = Command(() => LoadAsync(_connection?.ItemId), () => _connection is not null);
        Inspect = Command(() => LoadAsync(_connection?.ItemId, _offset, _run?.RunId), () => _run is not null);
        Newer = Command(() => LoadAsync(_connection?.ItemId, _offset - PageSize), () => _offset > 0);
        Older = Command(() => LoadAsync(_connection?.ItemId, _offset + PageSize), () => _older);
        Sync = Command(() => LoadAsync(_connection!.ItemId, mutation: async ct =>
            Require(await _api!.SyncAsync(_connection.ItemId, Guid.NewGuid(), ct))), () => _connection?.CanSync == true);
        Retry = Command(() => RecoverAsync(false), () => View?.CanRetry == true);
        RetryDelivery = Command(RetryDeliveryAsync, () => View?.CanRetryDelivery == true && HasReason);
        Revalidate = Command(() => RecoverAsync(true), () => View?.CanRevalidate == true);
        Refetch = Command(() => RecoverAsync(false, Reason.Trim()), () => View?.CanRefetch == true && HasReason);
        Exclude = Command(() => DecideAsync(FinancialReviewAction.Exclude), () => MayExclude && HasReason);
        Acknowledge = Command(() => DecideAsync(FinancialReviewAction.AcknowledgeVariance), () => MayAcknowledge && HasReason);
    }

    public IAsyncRelayCommand ShowHistory { get; }
    public IAsyncRelayCommand Inspect { get; }
    public IAsyncRelayCommand Newer { get; }
    public IAsyncRelayCommand Older { get; }
    public IAsyncRelayCommand Sync { get; }
    public IAsyncRelayCommand Retry { get; }
    public IAsyncRelayCommand RetryDelivery { get; }
    public IAsyncRelayCommand Revalidate { get; }
    public IAsyncRelayCommand Refetch { get; }
    public IAsyncRelayCommand Exclude { get; }
    public IAsyncRelayCommand Acknowledge { get; }
    public bool IsIdle => _pending is null;
    public string Status { get; private set; } = "Bank activity has not been loaded.";
    public int Page => _offset / PageSize + 1;
    public FinancialConnectionSummary[] Connections { get; private set; } = [];
    public FinancialSyncRun[] Runs { get; private set; } = [];
    public FinancialSyncRunView? View { get; private set; }
    public FinancialImportIssue[] Issues { get; private set; } = [];
    public bool MayExclude => View?.CanReview == true && Issue is { Resolved: false } issue && View.ExcludableIssueIds.Contains(issue.IssueId);
    public bool MayAcknowledge => View?.CanReview == true && Issue is { Code: "balance-variance", Resolved: false };
    private bool HasReason => !string.IsNullOrWhiteSpace(Reason) && Reason.Length <= 500;
    public bool NeedsReason => MayExclude || MayAcknowledge || View?.CanRefetch == true || View?.CanRetryDelivery == true;

    public FinancialConnectionSummary? Connection
    {
        get => _connection;
        set
        {
            if (!IsIdle || value == _connection)
                return;
            _connection = value;
            ClearRun();
            Status = "Select Show history to load this connection.";
            Notify();
        }
    }

    public FinancialSyncRun? Run
    {
        get => _run;
        set
        {
            if (!IsIdle || value == _run)
                return;
            _run = value;
            ClearDetails();
            Status = "Select Inspect run to load the evidence.";
            Notify();
        }
    }

    public FinancialImportIssue? Issue
    {
        get => _issue;
        set
        {
            if (!IsIdle || value == _issue)
                return;
            _issue = value;
            _reason = string.Empty;
            Notify();
        }
    }

    public string Reason
    {
        get => _reason;
        set
        {
            if (SetProperty(ref _reason, value))
                UpdateCommands();
        }
    }

    public string ConnectionSummary => Connection is { } c
        ? $"{c.AccessStatus} · {c.AccountIds.Count} accounts · Last publication {When(c.LastSuccessfulAt)} · Last attempt {c.LastAttempt?.Status.ToString() ?? "None"} · Next check {When(c.NextDueAt)}"
            + (c.Delivery is { } d ? $" · Reconciliation delivery: {d.Outstanding} waiting, {d.Exhausted} failed, {d.PendingReviewDates} account dates for review" : "")
            + (c.Delivery?.SuggestedRunId is { } id ? $" · Inspect run {id}" : "")
        : string.Empty;

    public string RunSummary => View?.Detail.Run is { } r
        ? $"{r.Status} · {(r.RetrievalComplete ? "Retrieval complete" : "Retrieval incomplete")} · {(r.ReceiptId.HasValue ? "Published" : "Unpublished")} · At import {r.Verification}\n" +
          $"Updated {When(r.UpdatedAt)} · Attempt {r.Attempt} · Pages {r.PageCount} · {r.FailureCode}\n" +
          (r.RetrievalComplete ? $"Received {r.Counts.Received} · Accepted {r.Counts.Accepted} · Duplicates {r.Counts.Duplicates} · Quarantined {r.Counts.Quarantined} · Excluded {r.Counts.Excluded}\n" +
              $"Booked at bank {r.Counts.Posted} · Pending {r.Counts.Pending} · Removals {r.Counts.Removed}" : string.Empty)
        : string.Empty;

    public IEnumerable<string> ControlTotals => View?.Detail.Controls.Select(DescribeControl) ?? [];

    private string DescribeControl(FinancialControlTotal c) =>
        $"{Connection?.AccountNames.GetValueOrDefault(c.AccountId)} · {c.AccountId} · {c.Currency} · {c.Verification} · {Date(c.From)} – {Date(c.Through)}\n" +
        $"Opening {Amount(c.Opening)} · Inflows {Amount(c.Inflows)} · Outflows {Amount(c.Outflows)} · Expected {Amount(c.ExpectedClosing)} · Statement {Amount(c.ObservedClosing)} · Variance {Amount(c.Variance)}";

    public IEnumerable<string> CurrentBalances
    {
        get
        {
            if (View?.Detail is not { } detail)
                yield break;
            if (detail.BalanceRefreshPending)
                yield return "Bank evidence changed. Refresh shortly for updated comparisons.";
            foreach (var item in detail.BalanceAssessments)
            {
                var reason = item.Reason switch
                {
                    FinancialBalanceReason.MissingClosing => "Missing closing statement",
                    FinancialBalanceReason.MissingOpening => "Missing opening statement",
                    FinancialBalanceReason.MissingTerminalBalance => "Missing booked close",
                    FinancialBalanceReason.ConflictingStatements => "Conflicting statement revisions",
                    FinancialBalanceReason.IncompleteStatement => "Incomplete statement",
                    FinancialBalanceReason.ExcludedActivity => "Excluded bank activity",
                    FinancialBalanceReason.InvalidActivity => "Invalid bank activity",
                    FinancialBalanceReason.MissingCoverage => "No booked activity in this window",
                    _ => "Compared"
                };
                yield return $"{DescribeControl(item.Control)}\n{reason} · {item.MovementCount} booked movements · " +
                    $"Statement revisions {item.OpeningRevision?.ToString() ?? "—"} to {item.ClosingRevision?.ToString() ?? "—"} · {When(item.RecordedAt)}";
            }
        }
    }

    public IEnumerable<string> Audit
    {
        get
        {
            if (View?.Detail is not { } d)
                yield break;
            yield return $"Run {d.Run.RunId} · Receipt {d.Run.ReceiptId?.ToString() ?? "None"}";
            foreach (var check in d.BalanceAssessments)
                yield return $"Assessment {check.AssessmentId} · Previous {check.PreviousAssessmentId?.ToString() ?? "None"} · " +
                    $"Opening batch {check.Control.OpeningBatchId} · Closing batch {check.Control.ClosingBatchId} · " +
                    $"Checkpoint {check.CheckpointVersion} · Feed receipt {check.FeedReceiptId} · Evidence {check.EvidenceDigest}";
            foreach (var f in d.FailedDeliveries)
                yield return $"Delivery failed · {f.AccountId} · {f.Currency} · {f.Code} · Attempts {f.Attempts}";
            foreach (var a in d.Attempts)
                yield return $"Attempt {a.Number} · Checkpoint {a.CheckpointVersion} · {a.Outcome} · {a.RequestedBy} {a.RefetchReason}";
            foreach (var p in d.Pages)
                yield return $"Attempt {p.Attempt} · Page {p.Ordinal} · Rows {p.Received} · {(p.HasMore ? "More expected" : "Final page")} · {p.RequestId} · {p.Digest}";
            foreach (var i in d.Exceptions.Where(i => i.Resolved))
                yield return $"Prior issue · {i.Code} · Row {i.SourceOrdinal}";
            foreach (var decision in d.Decisions)
                yield return $"{decision.Action} · {decision.Actor} · {When(decision.DecidedAt)} · {decision.Reason}";
            foreach (var r in d.Revisions)
                yield return $"{r.AccountId} · Revision {r.Revision} · {r.Operation} · Previous date {Date(r.PreviousDate)} · Booking date {Date(r.BookingDate)} · Cash {Amount(r.CashMovement)} {r.Currency}";
        }
    }

    private static string Amount(decimal? amount) => amount?.ToString(CultureInfo.InvariantCulture) ?? "—";
    private static string Date(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "—";
    private static string When(DateTimeOffset? instant) => instant?.UtcDateTime.ToString("u", CultureInfo.InvariantCulture) ?? "None recorded";

    public Task RefreshAsync(CancellationToken ct = default) => LoadAsync(_connection?.ItemId, _offset, _run?.RunId, ct: ct);

    public void Deactivate()
    {
        var pending = _pending;
        _pending = null;
        pending?.Cancel();
        Clear();
        Status = "Bank activity has not been loaded.";
        Notify();
    }

    private Task RecoverAsync(bool revalidate, string? reason = null)
    {
        var run = View!.Detail.Run;
        return LoadAsync(run.ItemId, _offset, run.RunId, async ct =>
            Require(await _api!.RecoverAsync(run.RunId, revalidate, new(run.ItemId, run.Version, reason), ct)));
    }

    private Task RetryDeliveryAsync()
    {
        var run = View!.Detail.Run;
        var failed = View.RetryableDelivery!;
        var request = new FinancialRecoveryRequest(run.ItemId, run.Version,
            Delivery: new(failed.AccountId, failed.Currency, failed.Cycle, Reason.Trim()));
        return LoadAsync(run.ItemId, _offset, run.RunId, async ct =>
            Require(await _api!.RecoverAsync(run.RunId, false, request, ct)));
    }

    private Task DecideAsync(FinancialReviewAction action)
    {
        var run = View!.Detail.Run;
        var request = new FinancialResolutionRequest(run.ItemId, run.RunId, run.Version, action, Reason.Trim());
        var id = Issue!.IssueId;
        return LoadAsync(run.ItemId, _offset, run.RunId, async ct => Require(await _api!.DecideAsync(id, request, ct)));
    }

    private async Task LoadAsync(string? itemId, int offset = 0, Guid? id = null,
        Func<CancellationToken, Task>? mutation = null, CancellationToken ct = default)
    {
        if (_api is null || !IsIdle)
            return;
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _pending = pending;
        var token = pending.Token;
        Status = mutation is null ? "Checking bank activity…" : "Submitting the request and checking its outcome…";
        Notify();
        try
        {
            if (mutation is not null)
                await mutation(token);
            token.ThrowIfCancellationRequested();
            var connections = Require(await _api.ConnectionsAsync(token));
            var connection = itemId is null ? connections.FirstOrDefault() : connections.Single(c => c.ItemId == itemId);
            var page = connection is null ? [] : Require(await _api.RunsAsync(connection.ItemId, offset, PageSize + 1, token));
            if (page.Any(r => r.ItemId != connection?.ItemId || r.ConnectionId != connection?.ConnectionId))
                throw new InvalidDataException();
            var runs = page.Take(PageSize).ToArray();
            var run = id.HasValue ? runs.Single(r => r.RunId == id) : runs.FirstOrDefault();
            var view = run is null ? null : Require(await _api.DetailAsync(run.ItemId, run.RunId, token));
            if (view is not null && (view.Detail.Run.RunId != run!.RunId || view.Detail.Run.ItemId != run.ItemId ||
                view.Detail.Run.ConnectionId != run.ConnectionId || view.Detail.Run.Version < run.Version ||
                view.Detail.BalanceAssessments.Any(a => a.AssessmentId == Guid.Empty || a.FeedReceiptId == Guid.Empty ||
                    a.CheckpointVersion < 1 || a.MovementCount < 0 || !connection!.AccountIds.Contains(a.Control.AccountId) ||
                    !Enum.IsDefined(a.Reason) || !Enum.IsDefined(a.Control.Verification) ||
                    (a.Control.Verification == FinancialVerification.Unavailable
                        ? a.Reason == FinancialBalanceReason.Compared || a.Control.Variance.HasValue || a.Control.ExpectedClosing.HasValue
                        : a.Reason != FinancialBalanceReason.Compared || !a.Control.Variance.HasValue ||
                          (a.Control.Verification == FinancialVerification.Verified) != (a.Control.Variance == 0) ||
                          !a.Control.Opening.HasValue || !a.Control.ObservedClosing.HasValue || !a.Control.ExpectedClosing.HasValue ||
                          !a.Control.From.HasValue || !a.Control.Through.HasValue ||
                          !a.Control.OpeningBatchId.HasValue || !a.Control.ClosingBatchId.HasValue))))
                throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            Connections = connections;
            _connection = connection;
            _offset = offset;
            _older = page.Length > PageSize;
            Runs = runs;
            _run = run;
            View = view;
            Issues = view?.Detail.Exceptions.Where(i => !i.Resolved).ToArray() ?? [];
            _issue = Issues.FirstOrDefault();
            _reason = string.Empty;
            Status = connection is null ? "No governed bank connections are visible. Check provider setup and account access."
                : connection.AccessStatus != "Linked" ? "Renew this bank's access in the browser: Settings, Your connections, Sign in to bank again."
                : view?.Guidance ?? "No synchronization runs recorded for this connection.";
        }
        catch (Exception ex)
        {
            if (_pending != pending)
                return;
            Clear();
            Status = ex switch
            {
                UnauthorizedAccessException => "Check your company and access to every mapped bank account.",
                InvalidOperationException => "The run or connection changed. Reload activity before deciding.",
                _ when mutation is not null => "Outcome unconfirmed. Reload activity before sending another request.",
                _ => "Bank activity unavailable. Check your connection and reload."
            };
        }
        finally
        {
            if (_pending == pending)
            {
                _pending = null;
                Notify();
            }
        }
    }

    private static T Require<T>(ApiResponse<T> response) where T : class =>
        response is { Success: true, StatusCode: 200, Data: not null } ? response.Data : throw (response.StatusCode switch
        {
            401 or 403 => new UnauthorizedAccessException(),
            409 => new InvalidOperationException(),
            _ => (Exception)new InvalidDataException()
        });

    private IAsyncRelayCommand Command(Func<Task> execute, Func<bool> allowed)
        => new AsyncRelayCommand(execute, () => IsIdle && allowed());

    private void Clear()
    {
        Connections = [];
        _connection = null;
        ClearRun();
    }

    private void ClearRun()
    {
        Runs = [];
        _offset = 0;
        _older = false;
        _run = null;
        ClearDetails();
    }

    private void ClearDetails()
    {
        View = null;
        Issues = [];
        _issue = null;
        _reason = string.Empty;
    }

    private void Notify()
    {
        RaisePropertyChanged(string.Empty);
        UpdateCommands();
    }

    private void UpdateCommands()
    {
        foreach (var command in new[] { ShowHistory, Inspect, Newer, Older, Sync, Retry, RetryDelivery, Revalidate, Refetch, Exclude, Acknowledge })
            command.NotifyCanExecuteChanged();
    }
}
