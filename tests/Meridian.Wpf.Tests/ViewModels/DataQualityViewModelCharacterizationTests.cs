using System.Reflection;
using System.Text.Json;
using System.Windows.Media;
using FluentAssertions;
using Meridian.Contracts.Api.Quality;
using Meridian.Ui.Services.DataQuality;
using Meridian.Ui.Services.Services;
using Meridian.Wpf.Models;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;
using ApiEndpointConfiguration = Meridian.Ui.Services.ApiEndpointConfiguration;
using ServiceUrlChangedEventArgs = Meridian.Ui.Services.ServiceUrlChangedEventArgs;
using RepairReceipt = Meridian.Contracts.Api.ApiResponse<Meridian.Contracts.Api.Quality.QualityGapRemediationResponse>;

namespace Meridian.Wpf.Tests.ViewModels;

/// <summary>
/// Characterization tests for the current JSON-to-model mapping behavior in DataQualityViewModel.
/// These pin the existing translation rules before transport and mapping logic move into dedicated services.
/// </summary>
public sealed class DataQualityViewModelCharacterizationTests
{
    private static readonly ApiEndpointConfiguration DashboardEndpoint = new("https://quality.invalid", 30, 60, 1);

    [Fact]
    public void BuildAlertModel_MapsNumericSeverityToCurrentPresentationModel()
    {
        using var viewModel = CreateSubject();
        using var document = JsonDocument.Parse("""
            {
              "id": "alert-42",
              "symbol": "SPY",
              "type": "StaleData",
              "description": "No trades received",
              "severity": 3
            }
            """);

        var result = InvokePrivate<AlertModel?>(viewModel, "BuildAlertModel", document.RootElement);

        result.Should().NotBeNull();
        result!.Id.Should().Be("alert-42");
        result.Symbol.Should().Be("SPY");
        result.AlertType.Should().Be("StaleData");
        result.Message.Should().Be("No trades received");
        result.Severity.Should().Be("Critical");
        ((SolidColorBrush)result.SeverityBrush).Color.Should().Be(Meridian.Wpf.Services.BrushRegistry.Error.Color);
    }

    [Fact]
    public void BuildAnomalyModel_MapsEnumIndexesAndFormatsTimestamp()
    {
        using var viewModel = CreateSubject();
        using var document = JsonDocument.Parse("""
            {
              "symbol": "AAPL",
              "description": "Gap detected",
              "severity": 1,
              "type": 10,
              "detectedAt": "2026-03-20T14:15:00Z"
            }
            """);

        var result = InvokePrivate<AnomalyModel?>(viewModel, "BuildAnomalyModel", document.RootElement);

        result.Should().NotBeNull();
        result!.Symbol.Should().Be("AAPL");
        result.Description.Should().Be("Gap detected");
        result.Type.Should().Be("CrossedMarket");
        result.Timestamp.Should().Be("Mar 20 14:15");
        result.SeverityColor.Color.Should().Be(Meridian.Wpf.Services.BrushRegistry.Warning.Color);
    }

    [Fact]
    public void BuildAlertModel_WhenPayloadIsNotObject_ReturnsNull()
    {
        using var viewModel = CreateSubject();
        using var document = JsonDocument.Parse("[]");

        var result = InvokePrivate<AlertModel?>(viewModel, "BuildAlertModel", document.RootElement);

        result.Should().BeNull();
    }

    [Fact]
    public void ApplySymbolFilter_WhenSearchMiss_HasClearRecoveryState()
    {
        using var viewModel = CreateSubject();
        viewModel.SymbolQuality.Add(new SymbolQualityModel { Symbol = "AAPL" });
        viewModel.SymbolQuality.Add(new SymbolQualityModel { Symbol = "MSFT" });

        viewModel.ApplySymbolFilter("QQQ");

        viewModel.FilteredSymbols.Should().BeEmpty();
        viewModel.HasNoSymbols.Should().BeTrue();
        viewModel.HasActiveSymbolFilter.Should().BeTrue();
        viewModel.SymbolFilterScopeText.Should().Be("Filtering monitored symbols by \"QQQ\".");
        viewModel.SymbolEmptyStateTitle.Should().Be("No monitored symbols match \"QQQ\".");
        viewModel.SymbolEmptyStateDetail.Should().Be("Clear the filter to return to the monitored-symbol quality list.");

        viewModel.ClearSymbolFilter();

        viewModel.FilteredSymbols.Select(symbol => symbol.Symbol).Should().Equal("AAPL", "MSFT");
        viewModel.HasNoSymbols.Should().BeFalse();
        viewModel.HasActiveSymbolFilter.Should().BeFalse();
        viewModel.SymbolFilterScopeText.Should().Be("Showing all monitored symbols.");
    }

    [Fact]
    public void SymbolQualityTable_ShouldExposeDenseTerminalColumns()
    {
        using var viewModel = CreateSubject();

        viewModel.SymbolQualityTable.Title.Should().Be("Data quality by symbol");
        viewModel.SymbolQualityTable.Rows.Should().BeSameAs(viewModel.FilteredSymbols);
        viewModel.SymbolQualityTable.Columns.Select(static column => column.Header).Should().ContainInOrder(
            "Symbol",
            "Score",
            "Grade",
            "Status",
            "Issues",
            "Last Update");
    }

    [Fact]
    public void SelectedSymbolQuality_ShouldOwnDrilldownStateAndCompareAvailability()
    {
        using var viewModel = CreateSubject();
        var symbol = new SymbolQualityModel
        {
            Symbol = "SPY",
            Score = 98.1,
            ScoreFormatted = "98.1%",
            Grade = "A",
            Status = "Healthy",
            Issues = "None",
            LastUpdate = DateTimeOffset.UtcNow,
            LastUpdateFormatted = "Now",
            Presentation = new DataQualitySymbolPresentation
            {
                Symbol = "SPY",
                Score = 98.1,
                ScoreFormatted = "98.1%",
                Grade = "A",
                Status = "Healthy"
            }
        };

        viewModel.SelectedSymbolQuality = symbol;

        viewModel.CanCompareSelectedSymbol.Should().BeTrue();
        viewModel.IsDrilldownVisible.Should().BeTrue();
        viewModel.DrilldownSymbolHeader.Should().Contain("SPY");

        viewModel.SelectedSymbolQuality = null;

        viewModel.CanCompareSelectedSymbol.Should().BeFalse();
        viewModel.IsDrilldownVisible.Should().BeFalse();
    }

    [Fact]
    public void ApplySymbolFilter_WhenSelectedRowIsFilteredOut_ShouldClearDrilldown()
    {
        using var viewModel = CreateSubject();
        var selected = new SymbolQualityModel
        {
            Symbol = "AAPL",
            Score = 99.0,
            ScoreFormatted = "99.0%",
            Grade = "A",
            Status = "Healthy",
            Presentation = new DataQualitySymbolPresentation
            {
                Symbol = "AAPL",
                Score = 99.0,
                ScoreFormatted = "99.0%",
                Status = "Healthy"
            }
        };
        viewModel.SymbolQuality.Add(selected);
        viewModel.SymbolQuality.Add(new SymbolQualityModel { Symbol = "MSFT" });
        viewModel.ApplySymbolFilter(string.Empty);
        viewModel.SelectedSymbolQuality = selected;

        viewModel.ApplySymbolFilter("MSFT");

        viewModel.SelectedSymbolQuality.Should().BeNull();
        viewModel.CanCompareSelectedSymbol.Should().BeFalse();
        viewModel.IsDrilldownVisible.Should().BeFalse();
        viewModel.FilteredSymbols.Should().ContainSingle(symbol => symbol.Symbol == "MSFT");
    }

    [Fact]
    public void ApplySymbolFilter_WhenLibraryIsEmpty_KeepsSetupEmptyState()
    {
        using var viewModel = CreateSubject();

        viewModel.ApplySymbolFilter("SPY");

        viewModel.FilteredSymbols.Should().BeEmpty();
        viewModel.HasNoSymbols.Should().BeTrue();
        viewModel.HasActiveSymbolFilter.Should().BeTrue();
        viewModel.SymbolEmptyStateTitle.Should().Be("No symbols are currently being monitored.");
        viewModel.SymbolEmptyStateDetail.Should().Be("Clear the filter or add symbols from the workspace before running quality checks.");

        viewModel.ClearSymbolFilter();

        viewModel.HasActiveSymbolFilter.Should().BeFalse();
        viewModel.SymbolEmptyStateDetail.Should().Be("Add symbols from the workspace before running quality checks.");
    }

    [Fact]
    public async Task RefreshAndRepairGap_UsesInjectedCompositeServicesAndRetainsExactRemediationIdentity()
    {
        var apiClient = Substitute.For<IDataQualityApiClient>();
        apiClient.Configuration.Returns(DashboardEndpoint);
        var presentationService = Substitute.For<IDataQualityPresentationService>();
        var observedAt = new DateTimeOffset(2026, 7, 15, 12, 0, 0, TimeSpan.Zero);
        var snapshot = new DataQualityPresentationSnapshot
        {
            IsAvailable = true,
            IsPartial = true,
            DashboardVersion = "quality-v42",
            OverallScore = 81.25,
            OverallScoreText = "81.3",
            OverallGradeText = "B",
            StatusText = "Partial evidence",
            Symbols =
            [
                new DataQualitySymbolPresentation
                {
                    Symbol = "AAPL",
                    Score = 81.25,
                    ScoreFormatted = "81.3%",
                    Grade = "B",
                    Status = "Warning",
                    Issues = "1 open gap",
                    LastUpdate = observedAt,
                    LastUpdateFormatted = "Now",
                    Components =
                    [
                        new QualityComponentResponse("StoredCompleteness", "Stored completeness", 0.4, 98.5, "Available", observedAt, 0, "Complete"),
                        new QualityComponentResponse("StreamingFreshness", "Streaming freshness", 0.35, null, "Unavailable", null, 0, "Feed offline"),
                        new QualityComponentResponse("AdapterGapIntegrity", "Adapter gap integrity", 0.25, 62.0, "Partial", observedAt, 1, "One gap")
                    ],
                    GapCount = 1
                }
            ],
            Gaps =
            [
                new DataQualityGapPresentation
                {
                    GapId = "gap-stable-17",
                    Symbol = "AAPL",
                    Provider = "polygon",
                    Description = "Missing minute bars",
                    Duration = "15m",
                    From = observedAt.AddMinutes(-15),
                    To = observedAt,
                    DashboardVersion = "quality-v42",
                    CanRepair = true
                }
            ]
        };
        presentationService
            .GetSnapshotAsync("7d", Arg.Any<CancellationToken>())
            .Returns(snapshot);
        apiClient
            .RequestGapRepairAsync(
                DashboardEndpoint,
                "AAPL",
                Arg.Is<QualityGapRemediationRequest>(request =>
                    request.GapId == "gap-stable-17" && request.DashboardVersion == "quality-v42"),
                Arg.Any<CancellationToken>())
            .Returns(RepairReceipt.Ok(new QualityGapRemediationResponse(
                "gap-stable-17",
                "AAPL",
                "Completed",
                "polygon",
                new DateOnly(2026, 7, 14),
                new DateOnly(2026, 7, 15),
                "repair-17",
                "Repair complete",
                "quality-v42",
                observedAt.AddMinutes(-15),
                observedAt)));

        using var viewModel = new DataQualityViewModel(
            LoggingService.Instance,
            NotificationService.Instance,
            apiClient,
            presentationService);

        await viewModel.RefreshAsync();

        viewModel.StatusText.Should().Be("Partial evidence");
        viewModel.SymbolQuality.Should().ContainSingle();
        viewModel.SymbolQuality[0].StoredCompletenessText.Should().Be("98.5");
        viewModel.SymbolQuality[0].StreamingFreshnessText.Should().Be("--");
        viewModel.SymbolQuality[0].AdapterIntegrityText.Should().Be("62.0");
        viewModel.Gaps.Should().ContainSingle(gap =>
            gap.GapId == "gap-stable-17" && gap.DashboardVersion == "quality-v42");

        (await viewModel.RepairGapAsync("gap-stable-17")).Should().BeTrue();
        viewModel.Gaps.Should().ContainSingle().Which.CanRepair.Should().BeFalse();
        viewModel.Gaps[0].DisabledReason.Should().Contain("Verify gap coverage");
        await viewModel.RefreshAsync();
        (await viewModel.RepairGapAsync("gap-stable-17")).Should().BeFalse();
        await apiClient.Received(1).RequestGapRepairAsync(
            DashboardEndpoint,
            "AAPL",
            Arg.Is<QualityGapRemediationRequest>(request =>
                request.GapId == "gap-stable-17" && request.DashboardVersion == "quality-v42"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RepairReview_ChangedRevisionDoesNotDispatchOrIncludeAdditionalRows()
    {
        var api = Substitute.For<IDataQualityApiClient>();
        var presentation = Substitute.For<IDataQualityPresentationService>();
        presentation.GetSnapshotAsync("7d", Arg.Any<CancellationToken>()).Returns(
            GapSnapshot("v1", "first"), GapSnapshot("v2", "first", "new"));
        using var viewModel = CreateSubject(api, presentation);
        await viewModel.RefreshAsync();
        var plan = viewModel.ReviewGapRepairs();
        await viewModel.RefreshAsync();

        (await viewModel.RepairReviewedGapsAsync(plan)).Should().BeFalse();
        viewModel.GapRepairStatus.Should().Contain("Not attempted 1").And.Contain("changed");
        viewModel.Gaps.Should().HaveCount(2);
        await api.DidNotReceiveWithAnyArgs().RequestGapRepairAsync(default!, default!, default!);
    }

    [Fact]
    public async Task RepairReview_FirstUnconfirmedResultRetainsRemainingRowsAndStopsTheBatch()
    {
        var api = Substitute.For<IDataQualityApiClient>();
        var presentation = Substitute.For<IDataQualityPresentationService>();
        var snapshot = GapSnapshot("v1", "first", "second", "third");
        var gap = snapshot.Gaps[0];
        presentation.GetSnapshotAsync("7d", Arg.Any<CancellationToken>()).Returns(snapshot);
        api.RequestGapRepairAsync(DashboardEndpoint, "SPY", Arg.Any<QualityGapRemediationRequest>(), Arg.Any<CancellationToken>())
            .Returns(RepairReceipt.Ok(new QualityGapRemediationResponse(
                "first", "SPY", "Completed", "synthetic", new DateOnly(2026, 1, 2), new DateOnly(2026, 1, 2),
                "receipt", "Complete", "v1", gap.From, gap.To)), RepairReceipt.Fail("Pending", 202));
        using var viewModel = CreateSubject(api, presentation);
        await viewModel.RefreshAsync();

        (await viewModel.RepairAllGapsAsync()).Should().BeFalse();

        viewModel.Gaps.Select(item => item.GapId).Should().Equal("first", "second", "third");
        viewModel.Gaps.Select(item => item.CanRepair).Should().Equal(false, true, true);
        viewModel.GapRepairStatus.Should().Contain("confirmed 1").And.Contain("Unconfirmed 1")
            .And.Contain("Not attempted 1").And.Contain("pending");
        await api.Received(2).RequestGapRepairAsync(DashboardEndpoint, "SPY",
            Arg.Any<QualityGapRemediationRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GapEvidence_OnlyCompleteDashboardCanReportNoOpenGaps()
    {
        var presentation = Substitute.For<IDataQualityPresentationService>();
        presentation.GetSnapshotAsync("7d", Arg.Any<CancellationToken>()).Returns(
            new DataQualityPresentationSnapshot(),
            new DataQualityPresentationSnapshot { IsAvailable = true, IsPartial = true },
            GapSnapshot("v2"));
        using var viewModel = CreateSubject(Substitute.For<IDataQualityApiClient>(), presentation);

        await viewModel.RefreshAsync();
        viewModel.GapScopeText.Should().Contain("incomplete");
        await viewModel.RefreshAsync();
        viewModel.GapScopeText.Should().Contain("incomplete");
        await viewModel.RefreshAsync();
        viewModel.GapScopeText.Should().Contain("No open gaps reported");
    }

    private static DataQualityPresentationSnapshot GapSnapshot(string revision, params string[] ids) => new()
    {
        IsAvailable = true,
        DashboardVersion = revision,
        Gaps = ids.Select(id => new DataQualityGapPresentation
        {
            GapId = id,
            Symbol = "SPY",
            Provider = "synthetic",
            DashboardVersion = revision,
            CanRepair = true,
            From = new DateTimeOffset(2026, 1, 2, 14, 15, 0, TimeSpan.Zero),
            To = new DateTimeOffset(2026, 1, 2, 14, 30, 0, TimeSpan.Zero)
        }).ToArray()
    };

    [Fact]
    public async Task SignOut_CancelsPendingAcknowledgementsAndDiscardsResultsOnTheSameHost()
    {
        var auth = global::Meridian.Wpf.Tests.Services.DesktopAuthenticationSessionTests.CreateSession("Development");
        var api = Substitute.For<IDataQualityApiClient>();
        api.Configuration.Returns(DashboardEndpoint);
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = CancellationToken.None;
        api.AcknowledgeAnomalyAsync(DashboardEndpoint, "same-id", Arg.Do<CancellationToken>(ct => token = ct))
            .Returns(pending.Task);
        var presentation = Substitute.For<IDataQualityPresentationService>();
        presentation.GetSnapshotAsync("7d", Arg.Any<CancellationToken>()).Returns(
            AlertSnapshot(("same-id", "Critical"), ("later", "Critical")),
            AlertSnapshot(("same-id", "Warning")));
        using var viewModel = new DataQualityViewModel(LoggingService.Instance, NotificationService.Instance,
            api, presentation, authenticationSession: auth);
        await viewModel.StartAsync();
        var batch = viewModel.AcknowledgeAllAlertsAsync();
        auth.SignOut();
        if (System.Windows.Application.Current?.Dispatcher is { } dispatcher)
            await dispatcher.InvokeAsync(() => { });
        token.IsCancellationRequested.Should().BeTrue();
        viewModel.Alerts.Should().BeEmpty();
        viewModel.CanAcknowledgeAlerts.Should().BeFalse();
        await viewModel.StartAsync();
        pending.SetResult(true);
        await batch;

        viewModel.Alerts.Should().ContainSingle(alert => alert.Id == "same-id" && alert.Severity == "Warning");
        viewModel.AcknowledgementStatus.Should().BeEmpty();
        await api.DidNotReceive().AcknowledgeAnomalyAsync(DashboardEndpoint, "later", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AcknowledgeAllAlerts_PartialFailure_KeepsUnacknowledgedAlertsListed()
    {
        // "Acknowledge All" used to clear every alert even when some acknowledgements failed,
        // hiding alerts the server still considered open.
        var apiClient = Substitute.For<IDataQualityApiClient>();
        apiClient.AcknowledgeAnomalyAsync(DashboardEndpoint, "alert-ok", Arg.Any<CancellationToken>()).Returns(true);
        apiClient.AcknowledgeAnomalyAsync(DashboardEndpoint, "alert-refused", Arg.Any<CancellationToken>()).Returns(false);
        apiClient.AcknowledgeAnomalyAsync(DashboardEndpoint, "alert-throws", Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw new System.Net.Http.HttpRequestException("boom"));
        var presentation = Substitute.For<IDataQualityPresentationService>();
        presentation.GetSnapshotAsync("7d", Arg.Any<CancellationToken>()).Returns(
            AlertSnapshot(("alert-ok", "Error"), ("alert-refused", "Error"), ("alert-throws", "Warning")));
        using var viewModel = CreateSubject(apiClient, presentation);
        await viewModel.RefreshAsync();
        viewModel.SelectedAlert = viewModel.Alerts[1];

        await viewModel.AcknowledgeAllAlertsAsync();

        viewModel.Alerts.Select(alert => alert.Id).Should().BeEquivalentTo(["alert-refused", "alert-throws"]);
        viewModel.SelectedAlert!.Id.Should().Be("alert-refused");
        viewModel.UnacknowledgedText.Should().Be("2");
        viewModel.AcknowledgementStatus.Should().Contain("Confirmed 1").And.Contain("Unconfirmed 2");
    }

    [Fact]
    public async Task AcknowledgeAllAlerts_RetainsOriginalFilterAndExcludesNewAlertsAndConcurrentCommands()
    {
        var apiClient = Substitute.For<IDataQualityApiClient>();
        var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        apiClient.AcknowledgeAnomalyAsync(DashboardEndpoint, "first", Arg.Any<CancellationToken>()).Returns(first.Task);
        apiClient.AcknowledgeAnomalyAsync(DashboardEndpoint, "second", Arg.Any<CancellationToken>()).Returns(true);
        var presentation = Substitute.For<IDataQualityPresentationService>();
        var initial = AlertSnapshot(("first", "Error"), ("hidden", "Warning"), ("second", "Error"));
        var updated = AlertSnapshot(("first", "Error"), ("hidden", "Warning"), ("second", "Error"), ("new", "Error"));
        presentation.GetSnapshotAsync("7d", Arg.Any<CancellationToken>()).Returns(initial, updated);
        using var viewModel = CreateSubject(apiClient, presentation);
        await viewModel.RefreshAsync();
        viewModel.ApplyAlertFilter("Error");
        viewModel.AlertScopeText.Should().Contain("2 visible").And.Contain("1 hidden");
        viewModel.AcknowledgeVisibleText.Should().Contain("(2)");

        var batch = viewModel.AcknowledgeAllAlertsAsync();
        viewModel.IsAcknowledging.Should().BeTrue();
        viewModel.CanAcknowledgeAlerts.Should().BeFalse();
        await viewModel.AcknowledgeAlertAsync("second");
        await viewModel.AcknowledgeAllAlertsAsync();
        viewModel.ApplyAlertFilter("Warning");
        await viewModel.RefreshAsync();
        first.SetResult(true);
        await batch;

        viewModel.IsAcknowledging.Should().BeFalse();
        viewModel.Alerts.Select(alert => alert.Id).Should().Equal("hidden");
        viewModel.AcknowledgementStatus.Should().Contain("Error filter").And.Contain("Confirmed 2");
        viewModel.ApplyAlertFilter("All");
        viewModel.Alerts.Select(alert => alert.Id).Should().Equal("hidden", "new");
        await apiClient.Received(1).AcknowledgeAnomalyAsync(DashboardEndpoint, "first", Arg.Any<CancellationToken>());
        await apiClient.Received(1).AcknowledgeAnomalyAsync(DashboardEndpoint, "second", Arg.Any<CancellationToken>());
        await apiClient.DidNotReceive().AcknowledgeAnomalyAsync(DashboardEndpoint, "hidden", Arg.Any<CancellationToken>());
        await apiClient.DidNotReceive().AcknowledgeAnomalyAsync(DashboardEndpoint, "new", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AcknowledgeAllAlerts_StoppingKeepsUnconfirmedAndUnattemptedRows()
    {
        var apiClient = Substitute.For<IDataQualityApiClient>();
        var active = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = CancellationToken.None;
        apiClient.AcknowledgeAnomalyAsync(DashboardEndpoint, "ok", Arg.Any<CancellationToken>()).Returns(true);
        apiClient.AcknowledgeAnomalyAsync(DashboardEndpoint, "pending", Arg.Do<CancellationToken>(ct => token = ct)).Returns(active.Task);
        var presentation = Substitute.For<IDataQualityPresentationService>();
        presentation.GetSnapshotAsync("7d", Arg.Any<CancellationToken>()).Returns(
            AlertSnapshot(("ok", "Critical"), ("pending", "Critical"), ("later", "Critical")));
        using var viewModel = CreateSubject(apiClient, presentation);
        await viewModel.RefreshAsync();

        var batch = viewModel.AcknowledgeAllAlertsAsync();
        viewModel.CancelAcknowledgement();
        token.IsCancellationRequested.Should().BeTrue();
        active.SetCanceled(token);
        await batch;

        viewModel.Alerts.Select(alert => alert.Id).Should().Equal("pending", "later");
        viewModel.AcknowledgementStatus.Should().Contain("Confirmed 1").And.Contain("Unconfirmed 1").And.Contain("Not attempted 1");
        viewModel.IsAcknowledging.Should().BeFalse();
        await apiClient.DidNotReceive().AcknowledgeAnomalyAsync(DashboardEndpoint, "later", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AcknowledgeAlert_LateRefreshCannotReintroduceConfirmedAlertAndOutageDisablesActions()
    {
        var apiClient = Substitute.For<IDataQualityApiClient>();
        apiClient.AcknowledgeAnomalyAsync(DashboardEndpoint, "ok", Arg.Any<CancellationToken>()).Returns(true);
        var presentation = Substitute.For<IDataQualityPresentationService>();
        var initial = AlertSnapshot(("ok", "Error"), ("pending", "Warning"));
        var delayed = new TaskCompletionSource<DataQualityPresentationSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        presentation.GetSnapshotAsync("7d", Arg.Any<CancellationToken>()).Returns(
            Task.FromResult(initial), delayed.Task, Task.FromResult(new DataQualityPresentationSnapshot { AlertsUnavailable = true }));
        using var viewModel = CreateSubject(apiClient, presentation);
        await viewModel.RefreshAsync();

        var refresh = viewModel.RefreshAsync();
        await viewModel.AcknowledgeAlertAsync("ok");
        delayed.SetResult(AlertSnapshot(("ok", "Error"), ("pending", "Warning"), ("new", "Critical")));
        await refresh;

        viewModel.Alerts.Select(alert => alert.Id).Should().Equal("pending", "new");
        viewModel.UnacknowledgedText.Should().Be("2");
        await viewModel.RefreshAsync();
        viewModel.Alerts.Select(alert => alert.Id).Should().Equal("pending", "new");
        viewModel.CanAcknowledgeAlerts.Should().BeFalse();
        viewModel.AlertScopeText.Should().Contain("unavailable");
        await viewModel.AcknowledgeAllAlertsAsync();
        await apiClient.DidNotReceive().AcknowledgeAnomalyAsync(DashboardEndpoint, "pending", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AcknowledgeAlerts_ServiceChangeStopsBatchAndLateConfirmationCannotRemoveTheNewHostsAlert()
    {
        var apiClient = Substitute.For<IDataQualityApiClient>();
        var active = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = CancellationToken.None;
        apiClient.AcknowledgeAnomalyAsync(DashboardEndpoint, "same-id", Arg.Do<CancellationToken>(ct => token = ct))
            .Returns(active.Task);
        var presentation = Substitute.For<IDataQualityPresentationService>();
        presentation.GetSnapshotAsync("7d", Arg.Any<CancellationToken>()).Returns(
            AlertSnapshot(("same-id", "Critical"), ("later", "Critical")),
            AlertSnapshot(("same-id", "Warning")));
        using var viewModel = CreateSubject(apiClient, presentation);
        await viewModel.StartAsync();
        viewModel.SelectedAlert = viewModel.Alerts[0];
        var batch = viewModel.AcknowledgeAllAlertsAsync();

        SwitchService(apiClient);

        if (System.Windows.Application.Current?.Dispatcher is { } dispatcher)
            await dispatcher.InvokeAsync(() => { });
        token.IsCancellationRequested.Should().BeTrue();
        viewModel.Alerts.Should().BeEmpty();
        viewModel.SelectedAlert.Should().BeNull();
        viewModel.CanAcknowledgeAlerts.Should().BeFalse();
        await viewModel.RefreshAsync();
        active.SetResult(true);
        await batch;

        viewModel.Alerts.Should().ContainSingle(alert => alert.Id == "same-id" && alert.Severity == "Warning");
        viewModel.CanAcknowledgeAlerts.Should().BeTrue();
        viewModel.AcknowledgementStatus.Should().Contain("Previous connection").And.Contain("Not attempted 1");
        await apiClient.DidNotReceive().AcknowledgeAnomalyAsync(
            Arg.Any<ApiEndpointConfiguration>(), "later", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Refresh_ServiceSwitchDiscardsDashboardThatReturnsAfterTheSwitch()
    {
        var apiClient = Substitute.For<IDataQualityApiClient>();
        var presentation = Substitute.For<IDataQualityPresentationService>();
        var delayed = new TaskCompletionSource<DataQualityPresentationSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        presentation.GetSnapshotAsync("7d", Arg.Any<CancellationToken>()).Returns(
            Task.FromResult(AlertSnapshot(("previous", "Critical"))), delayed.Task);
        using var viewModel = CreateSubject(apiClient, presentation);
        await viewModel.StartAsync();
        var refresh = viewModel.RefreshAsync();

        SwitchService(apiClient);
        delayed.SetResult(AlertSnapshot(("late", "Error")));
        await refresh;

        viewModel.Alerts.Should().BeEmpty();
        viewModel.CanAcknowledgeAlerts.Should().BeFalse();
        viewModel.UnacknowledgedText.Should().Be("--");
        await viewModel.AcknowledgeAllAlertsAsync();
        await apiClient.DidNotReceive().AcknowledgeAnomalyAsync(
            Arg.Any<ApiEndpointConfiguration>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private static void SwitchService(IDataQualityApiClient apiClient)
    {
        var next = DashboardEndpoint with { BaseUrl = "https://other.invalid", Revision = 2 };
        apiClient.Configuration.Returns(next);
        apiClient.ServiceUrlChanged += Raise.EventWith(apiClient, new ServiceUrlChangedEventArgs
        {
            OldUrl = DashboardEndpoint.BaseUrl,
            NewUrl = next.BaseUrl
        });
    }

    [Fact]
    public void ApplySymbolFilter_RebindsSelectedSymbolToItsUpdatedEvidence()
    {
        using var viewModel = CreateSubject();
        var old = new SymbolQualityModel { Symbol = "SPY", Presentation = new DataQualitySymbolPresentation { Symbol = "SPY" } };
        viewModel.SymbolQuality.Add(old);
        viewModel.ApplySymbolFilter("SP");
        viewModel.SelectedSymbolQuality = old;
        var current = new SymbolQualityModel
        {
            Symbol = "SPY",
            Presentation = new DataQualitySymbolPresentation { Symbol = "SPY", GapCount = 3 }
        };
        viewModel.SymbolQuality[0] = current;

        viewModel.ClearSymbolFilter();

        viewModel.SelectedSymbolQuality.Should().BeSameAs(current);
        viewModel.DrilldownGapsText.Should().Be("3");
    }

    private static DataQualityPresentationSnapshot AlertSnapshot(params (string Id, string Severity)[] alerts) => new()
    {
        UnacknowledgedText = alerts.Length.ToString(),
        AlertCountBadgeText = alerts.Length.ToString(),
        IsAlertCountBadgeVisible = alerts.Length > 0,
        Alerts = alerts.Select(alert => new DataQualityAlertPresentation
        {
            Id = alert.Id,
            Symbol = "SPY",
            Severity = alert.Severity,
            AlertType = "StaleData"
        }).ToArray()
    };

    private static DataQualityViewModel CreateSubject(
        IDataQualityApiClient? apiClient = null,
        IDataQualityPresentationService? presentationService = null)
    {
        apiClient ??= Substitute.For<IDataQualityApiClient>();
        apiClient.Configuration.Returns(DashboardEndpoint);
        return new DataQualityViewModel(
            LoggingService.Instance,
            NotificationService.Instance,
            apiClient,
            presentationService ?? new DataQualityPresentationService(apiClient));
    }

    private static T InvokePrivate<T>(object instance, string methodName, params object[] args)
    {
        var method = instance.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic);
        method.Should().NotBeNull($"expected private method {methodName} to exist");
        return (T)method!.Invoke(instance, args)!;
    }
}
