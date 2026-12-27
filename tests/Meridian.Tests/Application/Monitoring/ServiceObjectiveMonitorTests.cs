using FluentAssertions;
using Meridian.Application.Monitoring;
using Meridian.Contracts.Workstation;
using Meridian.Core.Monitoring.Core;
using Meridian.DataIntegration.Monitoring;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Meridian.Platform.Monitoring.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Meridian.Tests.Application.Monitoring;

public sealed class ServiceObjectiveMonitorTests
{
    private const string DropRate = "SLO-ING-002";
    private static readonly DateTimeOffset Start = new(2026, 12, 22, 15, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _time = new(Start);
    private readonly FakeReader _reader = new();
    private readonly AlertDispatcher _dispatcher = new();
    private readonly ServiceObjectiveMonitor _monitor;

    public ServiceObjectiveMonitorTests() =>
        _monitor = new ServiceObjectiveMonitor(_reader, _dispatcher, _time, NullLogger<ServiceObjectiveMonitor>.Instance);

    [Fact]
    public void SustainedViolation_RaisesOneAlertAfterTheHoldAndNamesTheRunbook()
    {
        _reader.Set(DropRate, 2.5);
        _monitor.Evaluate();
        _dispatcher.GetRecentAlerts().Should().BeEmpty("the drop-rate rule waits five minutes");
        Objective(DropRate).State.Should().Be(ServiceObjectiveStates.Violation);

        Advance(minutes: 5);
        Advance(minutes: 5);

        var alert = _dispatcher.GetRecentAlerts().Should().ContainSingle("one violation raises one alert").Subject;
        alert.Severity.Should().Be(AlertSeverity.Warning);
        alert.Title.Should().Be("Event Drop Rate is past its critical limit");
        alert.Message.Should().Contain("2.5%").And.Contain("1%").And.Contain("2026-12-22 15:00 UTC");
        alert.Context!["runbook"].Should().Be("docs/operators/operator-runbook.md#high-drop-rate");
        Objective(DropRate).AlertRaised.Should().BeTrue();
    }

    [Fact]
    public void BriefViolation_RaisesNothing()
    {
        _reader.Set(DropRate, 2.5);
        _monitor.Evaluate();
        _reader.Set(DropRate, 0.0);
        Advance(minutes: 4);
        _reader.Set(DropRate, 2.5);
        Advance(minutes: 2);

        _dispatcher.GetRecentAlerts().Should().BeEmpty("the hold restarts with each new violation");
    }

    [Fact]
    public void RecoveryAndLostReading_AreReportedDifferently()
    {
        RaiseDropRate();
        _reader.Set(DropRate, 0.0);
        Advance(minutes: 1);
        _dispatcher.GetRecentAlerts(1).Single().Title.Should().Be("Event Drop Rate is back inside its critical limit");

        RaiseDropRate();
        _reader.Missing(DropRate, "No events have been processed.");
        Advance(minutes: 1);

        var last = _dispatcher.GetRecentAlerts(1).Single();
        last.Title.Should().Be("Event Drop Rate can no longer be measured");
        last.Message.Should().Contain("not confirmed fixed");
        Objective(DropRate).State.Should().Be(ServiceObjectiveStates.NotMeasured);
        _dispatcher.GetRecentAlerts().Select(alert => alert.Id).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void ObjectiveWithNoReading_IsNotMeasuredNeverHealthy()
    {
        _monitor.GetBoard().EvaluatedAt.Should().BeNull();
        _monitor.Evaluate();

        _monitor.GetBoard().Objectives.Should().HaveCount(SloDefinitionRegistry.Instance.GetAll().Count)
            .And.OnlyContain(objective => objective.State == ServiceObjectiveStates.NotMeasured && objective.Reason != null);
    }

    [Theory]
    [InlineData("SLO-ST-001", 1, "Critical")]
    [InlineData("SLO-PC-001", 1, "Warning")]
    [InlineData("SLO-RC-001", 2, "Critical", 5)]
    public void ReadingAtTheCriticalValue_IsAViolation(string id, double value, string severity, int heldMinutes = 2)
    {
        _reader.Set(id, value);
        _monitor.Evaluate();
        Advance(minutes: heldMinutes);

        _dispatcher.GetRecentAlerts().Should().ContainSingle().Which.Severity.ToString().Should().Be(severity);
    }

    [Fact]
    public void Reconciliation_IsNotMeasuredUntilARunAndThenReportsTheWorstAccount()
    {
        ReconciliationHealth.Read(null).NotMeasuredReason.Should().Contain("No three-way reconciliation");

        ReconciliationHealth.Report(Guid.NewGuid(), 2);
        ReconciliationHealth.Report(Guid.NewGuid(), 0);
        ReconciliationHealth.Worst.Should().Be(2);
    }

    [Fact]
    public async Task HostedLoop_KeepsRunningAfterAFailedPass()
    {
        _reader.FailNextRead = true;
        _reader.Set("SLO-ST-001", 0);
        await _monitor.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 100 && _monitor.GetBoard().EvaluatedAt is null; i++)
            {
                _time.Advance(ServiceObjectiveMonitor.EvaluationInterval);
                await Task.Delay(10);
            }

            Objective("SLO-ST-001").State.Should().Be(ServiceObjectiveStates.Healthy);
        }
        finally
        {
            await _monitor.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void Registration_HostsTheLoopOnceHoweverOftenItIsCalled()
    {
        var services = new ServiceCollection().AddLogging()
            .AddServiceObjectiveMonitoring()
            .AddServiceObjectiveMonitoring();
        using var provider = services.BuildServiceProvider();

        provider.GetServices<IHostedService>().OfType<ServiceObjectiveMonitor>().Should().ContainSingle();
        provider.GetRequiredService<IAlertDispatcher>().Should().BeSameAs(provider.GetRequiredService<IAlertDispatcher>());
    }

    [Fact]
    public void Freshness_ReportsNearestRankAndRefusesClosedStaleOrEmptySnapshots()
    {
        var snapshot = Snapshot(Start, isOpen: true, 1_000, 2_000, 700_000);

        var open = TimeSpan.FromHours(2);

        ProcessServiceObjectiveReader.ReadFreshness(snapshot, Start, open, 1.0).Value.Should().Be(700_000);
        ProcessServiceObjectiveReader.ReadFreshness(snapshot, Start, open, 0.5).Value.Should().Be(2_000);
        ProcessServiceObjectiveReader.ReadFreshness(null, Start, open, 1.0).NotMeasuredReason.Should().Contain("No live feed");
        ProcessServiceObjectiveReader.ReadFreshness(snapshot, Start.AddMinutes(2), open, 1.0).NotMeasuredReason.Should().Contain("last reported");
        ProcessServiceObjectiveReader.ReadFreshness(Snapshot(Start, isOpen: false, 9_999_999), Start, open, 1.0)
            .NotMeasuredReason.Should().Contain("closed");
    }

    [Fact]
    public void Freshness_DoesNotBlameAQuietSymbolOrTheOvernightGap()
    {
        var quiet = Snapshot(Start, isOpen: true, 1_800_000);
        quiet = quiet with { SymbolStatuses = [quiet.SymbolStatuses[0] with { ThresholdSeconds = 3_600 }] };
        ProcessServiceObjectiveReader.ReadFreshness(quiet, Start, TimeSpan.FromHours(3), 1.0).Value
            .Should().Be(60_000, "half an hour is inside this symbol's own one-hour allowance");

        var overnight = Snapshot(Start, isOpen: true, 63_000_000);
        ProcessServiceObjectiveReader.ReadFreshness(overnight, Start, TimeSpan.FromMinutes(2), 1.0).Value
            .Should().Be(120_000, "the market has been open for two minutes");
    }

    [Fact]
    public void CircuitBreaker_NeedsADeliveredEventNotJustAMonitoredSymbol()
    {
        var subscribed = Snapshot(Start, isOpen: true, 1_000);
        var silent = subscribed with { SymbolStatuses = [subscribed.SymbolStatuses[0] with { LastEventTime = DateTimeOffset.MinValue }] };

        ProcessServiceObjectiveReader.ReadCircuitBreaker(default, silent).Value.Should().BeNull("every subscription may have failed");
        ProcessServiceObjectiveReader.ReadCircuitBreaker(default, subscribed).Value.Should().Be(0);
    }

    [Fact]
    public void PassRate_IsNotMeasuredUntilSomethingIsValidated()
    {
        var empty = new Dictionary<string, long>();
        ProcessServiceObjectiveReader.ReadPassRate(new ValidationMetricsSnapshot(0, 0, 100, empty, empty)).Value.Should().BeNull();
        ProcessServiceObjectiveReader.ReadPassRate(new ValidationMetricsSnapshot(10, 3, 70, empty, empty)).Value.Should().Be(70);
    }

    [Fact]
    public void Latency_MeasuresOnlyTheLastFiveMinutesAndNeedsEnoughEvents()
    {
        var bounds = PrometheusMetrics.ProcessingLatencyBuckets.Bounds;
        var slow = Array.IndexOf(bounds, 10_000d);
        var fast = Array.IndexOf(bounds, 100d);
        var reader = new ProcessServiceObjectiveReader();
        var counts = new long[bounds.Length + 1];

        reader.ReadLatency(Start, [.. counts]).Value.Should().BeNull("one sample has nothing to compare with");
        counts[slow] = ProcessServiceObjectiveReader.MinimumLatencySamples - 1;
        reader.ReadLatency(Start.AddMinutes(1), [.. counts]).Value.Should().BeNull();
        counts[slow] = 1_000;
        reader.ReadLatency(Start.AddMinutes(2), [.. counts]).Value.Should().BeInRange(5_000, 10_000);

        // Six minutes later the slow burst has left the window and only fast events remain.
        counts[fast] = 1_000;
        reader.ReadLatency(Start.AddMinutes(8), [.. counts]).Value.Should().BeLessThanOrEqualTo(100);
    }

    private void RaiseDropRate()
    {
        _reader.Set(DropRate, 2.5);
        Advance(minutes: 1);
        Advance(minutes: 6);
    }

    private void Advance(int minutes)
    {
        _time.Advance(TimeSpan.FromMinutes(minutes));
        _monitor.Evaluate();
    }

    private ServiceObjectiveDto Objective(string id) => _monitor.GetBoard().Objectives.Single(objective => objective.Id == id);

    private static SlaStatusSnapshot Snapshot(DateTimeOffset at, bool isOpen, params double[] ages) => new(
        at, ages.Length, ages.Length, 0, 0, 0, 0, 100, isOpen,
        ages.Select((age, i) => new SymbolSlaStatus(
            $"SYM{i}", at, TimeSpan.FromMilliseconds(age), age, SlaState.Healthy, 60, 0, null, isOpen)).ToArray());

    private sealed class FakeReader : IServiceObjectiveReader
    {
        private readonly Dictionary<string, ServiceObjectiveReading> _readings = [];

        public bool FailNextRead { get; set; }

        public void Set(string id, double value) => _readings[id] = ServiceObjectiveReading.Of(value);

        public void Missing(string id, string reason) => _readings[id] = ServiceObjectiveReading.Missing(reason);

        public IReadOnlyDictionary<string, ServiceObjectiveReading> Read(DateTimeOffset now)
        {
            if (FailNextRead)
            {
                FailNextRead = false;
                throw new InvalidOperationException("Synthetic read failure.");
            }

            return _readings;
        }
    }
}
