using Meridian.Contracts.Api;
using Meridian.Contracts.Integrations;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class FinancialSyncMonitorViewModelTests
{
    private readonly IWorkstationFinancialSyncApiClient _api = Substitute.For<IWorkstationFinancialSyncApiClient>();
    private readonly Guid _account = Guid.NewGuid();
    private readonly Guid _issue = Guid.NewGuid();
    private readonly FinancialSyncRun _run = new(Guid.NewGuid(), "bank", "operating", "sandbox", "transactions",
        FinancialSyncStatus.NeedsReview, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
        1, 2, true, null, null, new(2, 1, Quarantined: 1, Posted: 1), FinancialVerification.Unavailable, 8);
    private readonly FinancialConnectionSummary _connection;
    private readonly FinancialSyncRunView _view;

    public FinancialSyncMonitorViewModelTests()
    {
        _connection = new("bank", "Synthetic Bank", "operating", "sandbox", [_account], null, _run, "Linked", false, null)
        { Delivery = new(3, 1, 2) };
        var detail = new FinancialRunDetail(_run, [], [], [new(_issue, 1, _account, "unknown-removal", true)],
            [new(_account, "USD", null, null, null, 98765432101234.99999999m, 0m, null, null, null, FinancialVerification.Unavailable)], [], []);
        _view = new(detail, false, true, true, true, "Check this source.", [_issue]);
        _api.ConnectionsAsync(Arg.Any<CancellationToken>()).Returns(ApiResponse<FinancialConnectionSummary[]>.Ok([_connection]));
        _api.RunsAsync("bank", 0, 11, Arg.Any<CancellationToken>()).Returns(ApiResponse<FinancialSyncRun[]>.Ok([_run]));
        _api.DetailAsync("bank", _run.RunId, Arg.Any<CancellationToken>()).Returns(ApiResponse<FinancialSyncRunView>.Ok(_view));
    }

    [Fact]
    public async Task CurrentBalanceEvidence_IsSeparateFromPublishedRunControlsAndClearsOnRefresh()
    {
        var id = Guid.NewGuid();
        var proof = new FinancialBalanceAssessment(id, Guid.NewGuid(), DateTimeOffset.UtcNow, 4, Guid.NewGuid(),
            1, 2, 1, "digest", FinancialBalanceReason.Compared,
            new(_account, "USD", new(2026, 1, 1), new(2026, 1, 31), 100, 1, 0, 100.999999m, 101, -0.000001m,
                FinancialVerification.Variance, Guid.NewGuid(), Guid.NewGuid()));
        var current = _view with { Detail = _view.Detail with { BalanceAssessments = [proof] } };
        var pending = _view with { Detail = _view.Detail with { BalanceRefreshPending = true } };
        _api.DetailAsync("bank", _run.RunId, Arg.Any<CancellationToken>()).Returns(
            ApiResponse<FinancialSyncRunView>.Ok(current), ApiResponse<FinancialSyncRunView>.Ok(pending));
        var vm = new FinancialSyncMonitorViewModel(_api);
        await vm.RefreshAsync();
        vm.CurrentBalances.Single().Should().Contain("Variance -0.000001");
        vm.RunSummary.Should().Contain("At import");
        vm.ControlTotals.Single().Should().Contain("98765432101234.99999999");
        vm.Audit.Should().Contain(s => s.Contains(id.ToString()) && s.Contains("digest"));
        await vm.RefreshAsync();
        vm.CurrentBalances.Single().Should().Contain("Refresh shortly");
        vm.Audit.Should().NotContain(s => s.Contains(id.ToString()));
    }

    [Fact]
    public async Task LapsedAccess_SendsTheOperatorToTheBrowserRenewal()
    {
        _api.ConnectionsAsync(Arg.Any<CancellationToken>())
            .Returns(ApiResponse<FinancialConnectionSummary[]>.Ok([_connection with { AccessStatus = "Reconnect" }]));
        var vm = new FinancialSyncMonitorViewModel(_api);
        await vm.RefreshAsync();
        vm.Status.Should().Contain("in the browser").And.Contain("Sign in to bank again");
    }

    [Fact]
    public async Task DeliveryRetry_IsFencedAndDoesNotRefetchTheRun()
    {
        var failed = new FinancialDeliveryFailure(_account, "USD", 2, "worker-expired", 5);
        var run = _run with { Status = FinancialSyncStatus.Completed, ReceiptId = Guid.NewGuid() };
        var view = _view with
        {
            Detail = _view.Detail with { Run = run, FailedDeliveries = [failed] },
            CanReview = false,
            CanRefetch = false,
            CanRevalidate = false,
            RetryableDelivery = failed
        };
        _api.DetailAsync("bank", _run.RunId, Arg.Any<CancellationToken>()).Returns(ApiResponse<FinancialSyncRunView>.Ok(view));
        _api.RecoverAsync(_run.RunId, false, Arg.Any<FinancialRecoveryRequest>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<FinancialSyncRunView>.Ok(view));
        var vm = new FinancialSyncMonitorViewModel(_api);
        await vm.RefreshAsync();
        vm.NeedsReason.Should().BeTrue();
        vm.RetryDelivery.CanExecute(null).Should().BeFalse();
        vm.Reason = " Restored worker ";
        vm.RetryDelivery.CanExecute(null).Should().BeTrue();
        await vm.RetryDelivery.ExecuteAsync(null);
        await _api.Received(1).RecoverAsync(run.RunId, false, new("bank", run.Version,
            Delivery: new(_account, "USD", 2, "Restored worker")), Arg.Any<CancellationToken>());
        await _api.DidNotReceiveWithAnyArgs().SyncAsync(default!, default, default);
    }

    [Fact]
    public async Task Decision_RequiresReasonAndVersionAndDropsStaleActions()
    {
        var vm = new FinancialSyncMonitorViewModel(_api);
        await vm.RefreshAsync();
        vm.ConnectionSummary.Should().Contain("3 waiting, 1 failed, 2 account dates for review");
        vm.RunSummary.Should().Contain("Unpublished").And.Contain("Retrieval complete");
        vm.ControlTotals.Single().Should().Contain("98765432101234.99999999");
        vm.Retry.CanExecute(null).Should().BeFalse();
        vm.Refetch.CanExecute(null).Should().BeFalse();
        vm.Revalidate.CanExecute(null).Should().BeTrue();
        vm.Exclude.CanExecute(null).Should().BeFalse();
        vm.Reason = "  Checked prior history  ";
        vm.Exclude.CanExecute(null).Should().BeTrue();
        _api.DecideAsync(_issue, Arg.Any<FinancialResolutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<FinancialSyncRunView>.Fail("private", 409));
        await vm.Exclude.ExecuteAsync(null);
        await _api.Received(1).DecideAsync(_issue, new("bank", _run.RunId, 8, FinancialReviewAction.Exclude,
            "Checked prior history"), Arg.Any<CancellationToken>());
        vm.View.Should().BeNull();
        vm.Status.Should().Contain("changed").And.NotContain("private");
        vm.Exclude.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task Observer_NoWriteCommandsRegardlessOfLocalReason()
    {
        _api.DetailAsync("bank", _run.RunId, Arg.Any<CancellationToken>()).Returns(ApiResponse<FinancialSyncRunView>.Ok(
            _view with { CanReview = false, CanRevalidate = false, CanRefetch = false, ExcludableIssueIds = [] }));
        var vm = new FinancialSyncMonitorViewModel(_api);
        await vm.RefreshAsync();
        vm.Reason = "Checked";
        foreach (var command in new[] { vm.Exclude, vm.Sync, vm.Retry, vm.Revalidate, vm.Refetch, vm.Acknowledge })
            command.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task CorrectedEvidence_UsesTheOriginalRunWithoutReplayingAManualSync()
    {
        var vm = new FinancialSyncMonitorViewModel(_api);
        await vm.RefreshAsync();
        _api.RecoverAsync(_run.RunId, false, Arg.Any<FinancialRecoveryRequest>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<FinancialSyncRunView>.Ok(_view));
        vm.Reason = "Bank fixed the date";
        await vm.Refetch.ExecuteAsync(null);
        await _api.Received(1).RecoverAsync(_run.RunId, false, new("bank", 8, "Bank fixed the date"), Arg.Any<CancellationToken>());
        await _api.DidNotReceiveWithAnyArgs().SyncAsync(default!, default, default);
    }

    [Fact]
    public async Task Deactivation_CancelsAndDiscardsLateResponses()
    {
        var completion = new TaskCompletionSource<ApiResponse<FinancialConnectionSummary[]>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var captured = CancellationToken.None;
        _api.ConnectionsAsync(Arg.Any<CancellationToken>()).Returns(call =>
        {
            captured = call.Arg<CancellationToken>();
            return completion.Task;
        });
        var vm = new FinancialSyncMonitorViewModel(_api);
        var pending = vm.RefreshAsync();
        vm.Deactivate();
        captured.IsCancellationRequested.Should().BeTrue();
        completion.SetResult(ApiResponse<FinancialConnectionSummary[]>.Ok([_connection]));
        await pending;
        vm.Connections.Should().BeEmpty();
        vm.View.Should().BeNull();
    }

    [Theory]
    [InlineData(206)]
    [InlineData(403)]
    public async Task PartialOrDeniedEvidence_ClearsPreviousConnection(int status)
    {
        var vm = new FinancialSyncMonitorViewModel(_api);
        await vm.RefreshAsync();
        _api.ConnectionsAsync(Arg.Any<CancellationToken>()).Returns(status == 403
            ? ApiResponse<FinancialConnectionSummary[]>.Fail("sensitive", status)
            : ApiResponse<FinancialConnectionSummary[]>.Ok([_connection], status));
        await vm.RefreshAsync();
        vm.Connections.Should().BeEmpty();
        vm.View.Should().BeNull();
        vm.Status.Should().NotContain("sensitive");
    }
}
