using System.Net;
using System.Net.Http;
using System.Text.Json;
using FluentAssertions;
using Meridian.Infrastructure.Http;
using Meridian.Ui.Services;
using Meridian.Wpf.Models;
using Meridian.Wpf.Services;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.ViewModels;
using Xunit;

namespace Meridian.Wpf.Tests.Services;

/// <summary>
/// Covers the WPF Trading command bar's desk safety controls against the exit criterion: every
/// safety control either invokes the real shared execution service or is disabled with an explicit
/// not-wired state.
/// <para>
/// Before this, all five resolved to a pane-layout change plus confirmation copy — "Cancel-all
/// review opened", "Pause queued", "Risk acknowledgement captured locally for this workstation
/// session". An operator could press Cancel All during an incident and read text implying the book
/// was being cancelled while nothing had been asked of any broker. These tests pin the two
/// permitted outcomes and, specifically, that no control sits in the third state the criterion
/// exists to forbid: enabled, and doing nothing.
/// </para>
/// </summary>
public sealed class TradingSafetyCommandTests
{
    private static readonly string[] SafetyCommandIds =
        ["Pause", "Stop", "Flatten", "CancelAll", "AcknowledgeRisk"];

    /// <summary>
    /// The criterion as a single assertion: every safety control is either wired or disabled, and
    /// none is both enabled and unwired.
    /// </summary>
    [Fact]
    public void EverySafetyControl_IsEitherWiredOrExplicitlyDisabled()
    {
        var commands = TradingWorkspaceShellPresentationService.BuildCommandGroup();
        var safety = commands.PrimaryCommands
            .Concat(commands.SecondaryCommands)
            .Where(command => SafetyCommandIds.Contains(command.Id))
            .ToList();

        safety.Should().HaveCount(SafetyCommandIds.Length, "the bar must still publish every safety control");

        foreach (var command in safety)
        {
            var wired = TradingSafetyCommandService.IsSafetyCommand(command.Id);
            if (wired)
            {
                command.IsEnabled.Should().BeTrue($"{command.Id} reaches the shared execution service");
            }
            else
            {
                command.IsEnabled.Should().BeFalse($"{command.Id} reaches no execution service, so it must not be pressable");
                command.DisabledReason.Should().NotBeNullOrWhiteSpace(
                    $"{command.Id} must say why it cannot run, not just refuse silently");
            }
        }
    }

    /// <summary>
    /// The layout mapper no longer narrates desk actions. Its confirmation text is what made the
    /// dead buttons convincing, and the wired commands now report the service's own outcome.
    /// </summary>
    [Theory]
    [InlineData("Pause")]
    [InlineData("Stop")]
    [InlineData("Flatten")]
    [InlineData("CancelAll")]
    [InlineData("AcknowledgeRisk")]
    public void SafetyCommands_CarryNoConfirmationCopyOfTheirOwn(string commandId)
    {
        var request = TradingWorkspaceShellPresentationService.CreateActionRequest(commandId);

        request.StatusMessage.Should().BeNull(
            "pane layout must not claim a desk action took place");
    }

    [Fact]
    public async Task WiredCommands_ReachTheSharedExecutionService()
    {
        var client = new RecordingSafetyControlClient();
        var service = CreateService(client);

        (await service.ExecuteAsync("CancelAll")).Succeeded.Should().BeTrue();
        (await service.ExecuteAsync("Stop")).Succeeded.Should().BeTrue();

        client.CancelAllCalls.Should().Be(1);
        client.HaltCalls.Should().Be(1);
    }

    /// <summary>
    /// The sweep's own verdict reaches the operator unchanged. A WPF surface that rewrote a
    /// partial cancellation as "cancel-all issued" would reintroduce the claim the server-side
    /// sweep exists to refuse.
    /// </summary>
    [Fact]
    public async Task PartialCancellation_IsReportedAsFailure_WithTheServiceMessageIntact()
    {
        var client = new RecordingSafetyControlClient
        {
            CancelAllResult = new SafetyCommandOutcome(
                false,
                "Kill-switch cancel-all cancelled 1 of 2 open order(s); 1 still working and requiring manual cancellation: ord-2 (MSFT).")
        };

        var outcome = await CreateService(client).ExecuteAsync("CancelAll");

        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("ord-2", "the operator needs the order that survived");
    }

    /// <summary>
    /// A host composed without the client must not report a halt. Silence here is the failure
    /// mode: the operator walks away believing the desk is stopped.
    /// </summary>
    [Fact]
    public async Task WithoutAComposedClient_TheCommandReportsThatNothingWasSent()
    {
        var outcome = await CreateService(safetyControlClient: null).ExecuteAsync("Stop");

        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("not sent");
    }

    [Theory]
    [InlineData("Pause")]
    [InlineData("Flatten")]
    [InlineData("AcknowledgeRisk")]
    [InlineData("PositionBlotter")]
    public async Task UnwiredAndNavigationCommands_AreNotTreatedAsSafetyCommands(string commandId)
    {
        TradingSafetyCommandService.IsSafetyCommand(commandId).Should().BeFalse();

        var client = new RecordingSafetyControlClient();
        var outcome = await CreateService(client).ExecuteAsync(commandId);

        outcome.Succeeded.Should().BeFalse();
        client.CancelAllCalls.Should().Be(0);
        client.HaltCalls.Should().Be(0);
    }

    // ================================================================
    // Shell dispatch: the command bar path must reach the service.
    // The service-level tests above cannot catch a dead seam — a fully
    // implemented, DI-registered service that no ViewModel ever calls.
    // ================================================================

    [Fact]
    public async Task PressingCancelAllInTheShell_ReachesTheSharedExecutionService_AndReportsItsVerdict()
    {
        var client = new RecordingSafetyControlClient();
        var viewModel = new TradingWorkspaceShellViewModel(
            presentationService: null,
            safetyCommands: CreateService(client));

        await viewModel.ExecuteCommandActionAsync("CancelAll");

        client.CancelAllCalls.Should().Be(1);
        viewModel.DeskActionStatusText.Should().Be(
            client.CancelAllResult.Message,
            "the operator must read the sweep's own verdict, not local confirmation copy");
    }

    [Fact]
    public async Task PressingStopInTheShell_HaltsTrading_AndStillOpensTheVerificationPane()
    {
        var client = new RecordingSafetyControlClient();
        var viewModel = new TradingWorkspaceShellViewModel(
            presentationService: null,
            safetyCommands: CreateService(client));
        TradingWorkspaceShellActionRequest? raised = null;
        viewModel.ActionRequested += (_, request) => raised = request;

        await viewModel.ExecuteCommandActionAsync("Stop");

        client.HaltCalls.Should().Be(1);
        viewModel.DeskActionStatusText.Should().Be("Trading halted.");
        raised.Should().NotBeNull("pane layout still belongs to the mapper");
        raised!.Value.PageTag.Should().Be("RunRisk");
    }

    [Fact]
    public async Task ShellComposedWithoutASafetyService_ReportsThatNothingWasSent()
    {
        var viewModel = new TradingWorkspaceShellViewModel();

        await viewModel.ExecuteCommandActionAsync("Stop");

        viewModel.DeskActionStatusText.Should().Contain(
            "not sent",
            "a halt that never reached the execution service must never read like a halt");
    }

    [Fact]
    public async Task SyntheticTransport_PreservesUnfilteredCommandsAndIndependentOutcomes()
    {
        var requests = new List<(HttpMethod Method, string Path, string? Body, bool NoAutomaticRetries)>();
        using var api = new ApiClientService(new StubFactory(async (request, ct) =>
        {
            requests.Add((request.Method, request.RequestUri!.PathAndQuery,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(ct),
                request.Options.TryGetValue(SharedResiliencePolicies.ProviderOwnsRetries, out var suppressed) && suppressed));
            var json = requests.Count == 1
                ? """
                  {"actionId":"a1","message":"Tracked order cancelled.","status":"Completed","requested":1,
                   "cancelled":1,"stillWorking":[],"brokerViewUnavailable":true}
                  """
                : """
                  {"circuitBreaker":{"isOpen":true},"sweep":{"outcome":"Partial","requested":2,"cancelled":1,
                   "stillWorking":[{"orderId":"ord2","symbol":"XYZ","reason":"Pending"}]}}
                  """;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }));
        var service = CreateService(new ExecutionSafetyControlClient(api));

        var cancel = await service.ExecuteAsync("CancelAll");
        var halt = await service.ExecuteAsync("Stop");

        requests.Should().HaveCount(2);
        requests.Should().OnlyContain(request => request.NoAutomaticRetries);
        requests[0].Method.Should().Be(HttpMethod.Post);
        requests[0].Path.Should().Be("/api/execution/orders/cancel-all");
        requests[0].Body.Should().BeNull();
        requests[1].Method.Should().Be(HttpMethod.Post);
        requests[1].Path.Should().Be("/api/execution/controls/circuit-breaker");
        using var body = JsonDocument.Parse(requests[1].Body!);
        body.RootElement.GetProperty("isOpen").GetBoolean().Should().BeTrue();
        body.RootElement.TryGetProperty("fundAccountId", out _).Should().BeFalse();
        cancel.Succeeded.Should().BeFalse();
        cancel.Receipt!.Headline.Should().Contain("Verify broker orders");
        halt.Succeeded.Should().BeFalse();
        halt.Receipt!.Headline.Should().Contain("Circuit breaker open");
        halt.Receipt.Details.Should().Contain("Cancelled 1 of 2").And.NotContain("ord2").And.NotContain("XYZ");
    }

    [Fact]
    public async Task Recovery_PreservesTheReceiptOnReadinessRefreshAndOpensOnlyReadOnlyWorkingOrders()
    {
        var client = new RecordingSafetyControlClient();
        var vm = new TradingWorkspaceShellViewModel(safetyCommands: CreateService(client));
        await vm.ExecuteCommandActionAsync("CancelAll");
        await vm.RefreshAsync();
        vm.DeskActionStatusText.Should().Be(client.CancelAllResult.Message);
        TradingWorkspaceShellActionRequest? navigation = null;
        vm.ActionRequested += (_, request) => navigation = request;
        vm.ReviewWorkingOrdersCommand.Execute(null);
        navigation!.Value.PageTag.Should().Be("WorkingOrders");
        client.CancelAllCalls.Should().Be(1);
        client.HaltCalls.Should().Be(0);

        vm.Stop();
        vm.SafetyReceipt.Should().BeNull();
        vm.DeskActionStatusText.Should().NotBe(client.CancelAllResult.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateReceipt_DoesNotReplaceANewerActionOrLeakAfterLeavingTheDesk(bool leave)
    {
        var pending = new TaskCompletionSource<SafetyCommandOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new RecordingSafetyControlClient { PendingCancel = pending.Task };
        var vm = new TradingWorkspaceShellViewModel(safetyCommands: CreateService(client));
        var older = vm.ExecuteCommandActionAsync("CancelAll");
        if (leave)
            vm.Stop();
        else
            await vm.ExecuteCommandActionAsync("Stop");
        pending.SetResult(new SafetyCommandOutcome(false, "ord-old"));
        await older;

        vm.DeskActionStatusText.Should().NotContain("ord-old");
        if (leave)
            vm.SafetyReceipt.Should().BeNull();
        else
            vm.DeskActionStatusText.Should().Be("Trading halted.");
    }

    [Fact]
    public async Task PendingCommands_PreventDuplicateSweepsWithoutDelayingEmergencyStop()
    {
        var cancel = new TaskCompletionSource<SafetyCommandOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = new TaskCompletionSource<SafetyCommandOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new RecordingSafetyControlClient { PendingCancel = cancel.Task, PendingStop = stop.Task };
        var vm = new TradingWorkspaceShellViewModel(safetyCommands: CreateService(client));

        var first = vm.ExecuteCommandActionAsync("CancelAll");
        var duplicate = vm.ExecuteCommandActionAsync("CancelAll");
        var emergency = vm.ExecuteCommandActionAsync("Stop");
        var repeatedStop = vm.ExecuteCommandActionAsync("Stop");
        client.HaltCalls.Should().Be(1);
        cancel.SetResult(new SafetyCommandOutcome(true, "Completed local cancellation"));
        await Task.WhenAll(first, duplicate);
        var secondCancel = vm.ExecuteCommandActionAsync("CancelAll");
        stop.SetResult(SafetyCommandOutcome.Failed("Stop"));
        await Task.WhenAll(emergency, repeatedStop, secondCancel);

        client.CancelAllCalls.Should().Be(1);
        vm.DeskActionStatusText.Should().Contain("Stop outcome unknown");
    }

    [Fact]
    public async Task ChangedHost_DiscardsTheDisplayedReceiptAndLateResponses()
    {
        var pending = new TaskCompletionSource<SafetyCommandOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new RecordingSafetyControlClient { PendingStop = pending.Task };
        var vm = new TradingWorkspaceShellViewModel(safetyCommands: CreateService(client));
        await vm.StartAsync();
        await vm.ExecuteCommandActionAsync("CancelAll");
        vm.SafetyReceipt.Should().NotBeNull();
        client.SwitchHost();
        vm.SafetyReceipt.Should().BeNull();

        var older = vm.ExecuteCommandActionAsync("Stop");
        client.SwitchHost();
        pending.SetResult(new SafetyCommandOutcome(false, "prior host"));
        await older;
        vm.SafetyReceipt.Should().BeNull();
        vm.DeskActionStatusText.Should().NotContain("prior host");
        vm.Stop();
    }

    [Fact]
    public async Task DockFailure_CannotPreventStopOrOverwriteTheServiceVerdict()
    {
        var client = new RecordingSafetyControlClient();
        var vm = new TradingWorkspaceShellViewModel(safetyCommands: CreateService(client));
        vm.ActionRequested += (_, _) => throw new InvalidOperationException("private diagnostic");

        await vm.ExecuteCommandActionAsync("Stop");

        client.HaltCalls.Should().Be(1);
        vm.DeskActionStatusText.Should().Be("Trading halted.");
        vm.SafetyReceipt!.Details.Should().Contain("pane could not open").And.NotContain("private diagnostic");
    }

    [Fact]
    public async Task DisconnectedDesk_ShowsUncertaintyWithoutRepeatingTheCommandOrExposingDiagnostics()
    {
        var client = new RecordingSafetyControlClient
        {
            PendingCancel = Task.FromException<SafetyCommandOutcome>(new HttpRequestException("private diagnostic"))
        };
        var vm = new TradingWorkspaceShellViewModel(safetyCommands: CreateService(client));
        await vm.ExecuteCommandActionAsync("CancelAll");

        client.CancelAllCalls.Should().Be(1);
        vm.DeskActionStatusText.Should().Contain("outcome unknown").And.NotContain("private diagnostic");
        vm.SafetyReceipt!.Details.Should().Contain("before retrying");
    }

    [Fact]
    public void TradingShell_ExposesScopeAndSelectableReceiptWithoutASecondSubmissionControl()
    {
        var xaml = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(
            @"src\Meridian.Wpf\Features\Trading\Shell\TradingWorkspaceShellPage.xaml"));
        xaml.Should().Contain("TradingSafetyScope").And.Contain("filters do not narrow");
        xaml.Should().Contain("TradingSafetyVerdict").And.Contain("AutomationProperties.LiveSetting=\"Assertive\"");
        xaml.Should().Contain("SafetyReceipt.Details, Mode=OneWay").And.Contain("IsReadOnly=\"True\"");
        xaml.Should().Contain("ReviewWorkingOrdersCommand");
    }

    private static TradingSafetyCommandService CreateService(
        IExecutionSafetyControlClient? safetyControlClient) => new(safetyControlClient);

    private sealed class RecordingSafetyControlClient : IExecutionSafetyControlClient
    {
        public event EventHandler<ServiceUrlChangedEventArgs>? ServiceUrlChanged;

        public void SwitchHost() => ServiceUrlChanged?.Invoke(this, new ServiceUrlChangedEventArgs());

        public int CancelAllCalls { get; private set; }

        public int HaltCalls { get; private set; }
        public Task<SafetyCommandOutcome>? PendingCancel { get; init; }
        public Task<SafetyCommandOutcome>? PendingStop { get; init; }

        public SafetyCommandOutcome CancelAllResult { get; init; } =
            new(true, "Kill-switch cancel-all cancelled 2 of 2 open order(s).");

        public Task<SafetyCommandOutcome> CancelAllOrdersAsync(CancellationToken ct = default)
        {
            CancelAllCalls++;
            return PendingCancel ?? Task.FromResult(CancelAllResult);
        }

        public Task<SafetyCommandOutcome> HaltTradingAsync(string reason, CancellationToken ct = default)
        {
            HaltCalls++;
            return PendingStop ?? Task.FromResult(new SafetyCommandOutcome(true, "Trading halted."));
        }
    }

    private sealed class StubFactory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(send));
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
