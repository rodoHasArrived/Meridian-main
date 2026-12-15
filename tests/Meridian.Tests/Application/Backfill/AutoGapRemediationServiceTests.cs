using System.Net.Http;
using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Meridian.Application.Scheduling;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Resilience;
using Meridian.Tests.TestHelpers;
using Xunit;
using AppBackfillRequest = Meridian.Application.Backfill.BackfillRequest;
using QualityDataGap = Meridian.DataIntegration.Monitoring.DataQuality.DataGap;
using QualityGapSeverity = Meridian.DataIntegration.Monitoring.DataQuality.GapSeverity;
using StorageGapAnalysisResult = Meridian.Infrastructure.Adapters.Core.GapAnalysisResult;
using Meridian.Contracts.Backfill;

namespace Meridian.Tests.Application.Backfill;

/// <summary>
/// Guards automatic gap remediation for provider interruption and batch gap-scan recovery scenarios.
/// </summary>
public sealed class AutoGapRemediationServiceTests
{
    [Fact]
    public async Task LiveQualityGap_DefaultPolicy_DoesNotStartBackfill()
    {
        var gateway = new FakeGateway();
        var history = new BackfillExecutionHistory();
        await using var quality = CreateQualityServiceWithShortGapThreshold();
        using var service = new AutoGapRemediationService(gateway, history, quality);

        PublishLiveGap(quality);

        gateway.Calls.Should().Be(0);
        history.GetRecentExecutions(10).Should().BeEmpty();
    }

    [Fact]
    public async Task LiveQualityGap_ExplicitlyEnabledPolicy_StartsBackfill()
    {
        var gateway = new FakeGateway();
        var history = new BackfillExecutionHistory();
        await using var quality = CreateQualityServiceWithShortGapThreshold();
        using var service = new AutoGapRemediationService(
            gateway,
            history,
            quality,
            AutoGapRemediationPolicy.Default with { Enabled = true });

        PublishLiveGap(quality);

        gateway.Calls.Should().Be(1);
        history.GetRecentExecutions(10).Should().ContainSingle();
    }

    [Fact]
    public void BackfillRemediationSlaPolicy_CriticalWorkflow_RequiresSameBusinessDayOwnerAssignment()
    {
        var observedAt = new DateTimeOffset(2026, 06, 30, 14, 00, 00, TimeSpan.Zero);
        var policy = new BackfillRemediationSlaPolicy(
            StandardWindow: TimeSpan.FromHours(48),
            SameBusinessDayWindow: TimeSpan.FromHours(8));

        var decision = policy.Classify(
            AutoRemediationTriggerSource.QualityAlert,
            severity: "Critical",
            downstreamWorkflow: "Accounting Close",
            observedAtUtc: observedAt);

        decision.Tier.Should().Be(BackfillRemediationSlaTier.SameBusinessDay);
        decision.RequiresOwnerAssignment.Should().BeTrue();
        decision.DownstreamWorkflow.Should().Be("accounting close");
        decision.ReasonCode.Should().Be("CriticalWorkflow");
        decision.DueAtUtc.Should().Be(observedAt.AddHours(8));
    }

    [Fact]
    public async Task DuplicateTrigger_IsSuppressedByIdempotencyAndCooldown()
    {
        var gateway = new FakeGateway();
        var history = new BackfillExecutionHistory();
        var service = new AutoGapRemediationService(
            gateway,
            history,
            policy: new AutoGapRemediationPolicy(
                MinimumGapDuration: TimeSpan.FromMinutes(1),
                MinimumGapSize: 1,
                SymbolCooldown: TimeSpan.FromMinutes(30),
                ProviderCooldown: TimeSpan.Zero,
                MaxConcurrentRemediations: 2,
                DefaultProvider: "stooq"));

        var gap = new QualityDataGap(
            Symbol: "AAPL",
            EventType: "Trade",
            GapStart: DateTimeOffset.UtcNow.AddMinutes(-10),
            GapEnd: DateTimeOffset.UtcNow.AddMinutes(-5),
            Duration: TimeSpan.FromMinutes(5),
            MissedSequenceStart: 1,
            MissedSequenceEnd: 10,
            EstimatedMissedEvents: 10,
            Severity: QualityGapSeverity.Significant,
            PossibleCause: null);

        await service.HandleDataQualityGapAsync(gap);
        await service.HandleDataQualityGapAsync(gap);

        gateway.Calls.Should().Be(1);
        history.GetRecentExecutions(10).Should().HaveCount(1);
    }

    [Fact]
    public async Task ConcurrentDuplicateTrigger_HasSingleIdempotencyOwner()
    {
        var gateway = new FirstCallBlockingGateway();
        var history = new BackfillExecutionHistory();
        using var service = new AutoGapRemediationService(
            gateway,
            history,
            policy: new AutoGapRemediationPolicy(
                MinimumGapDuration: TimeSpan.FromMinutes(1),
                MinimumGapSize: 1,
                SymbolCooldown: TimeSpan.FromMinutes(30),
                ProviderCooldown: TimeSpan.Zero,
                MaxConcurrentRemediations: 2,
                DefaultProvider: "stooq"));
        var gap = new QualityDataGap(
            Symbol: "AAPL",
            EventType: "Trade",
            GapStart: DateTimeOffset.UtcNow.AddMinutes(-10),
            GapEnd: DateTimeOffset.UtcNow.AddMinutes(-5),
            Duration: TimeSpan.FromMinutes(5),
            MissedSequenceStart: 1,
            MissedSequenceEnd: 10,
            EstimatedMissedEvents: 10,
            Severity: QualityGapSeverity.Significant,
            PossibleCause: null);

        var first = service.HandleDataQualityGapAsync(gap);
        try
        {
            await gateway.FirstCallEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var duplicate = await service
                .RequestDataQualityGapAsync(gap)
                .WaitAsync(TimeSpan.FromSeconds(5));
            duplicate.Outcome.Should().Be(AutoRemediationOutcome.Skipped);
        }
        finally
        {
            gateway.ReleaseFirstCall();
        }

        await first.WaitAsync(TimeSpan.FromSeconds(5));

        gateway.Calls.Should().Be(1);
        history.GetRecentExecutions(10).Should().ContainSingle();
    }

    [Fact]
    public async Task PostSlotCancellation_IsRecordedPropagatedAndReleasesIdempotencyClaim()
    {
        var gateway = new FirstCallBlockingGateway();
        var history = new BackfillExecutionHistory();
        using var service = new AutoGapRemediationService(
            gateway,
            history,
            policy: new AutoGapRemediationPolicy(
                MinimumGapDuration: TimeSpan.FromMinutes(1),
                MinimumGapSize: 1,
                SymbolCooldown: TimeSpan.FromMinutes(30),
                ProviderCooldown: TimeSpan.Zero,
                MaxConcurrentRemediations: 1,
                DefaultProvider: "stooq"));
        var gap = new QualityDataGap(
            Symbol: "AAPL",
            EventType: "Trade",
            GapStart: DateTimeOffset.UtcNow.AddMinutes(-10),
            GapEnd: DateTimeOffset.UtcNow.AddMinutes(-5),
            Duration: TimeSpan.FromMinutes(5),
            MissedSequenceStart: 1,
            MissedSequenceEnd: 10,
            EstimatedMissedEvents: 10,
            Severity: QualityGapSeverity.Significant,
            PossibleCause: null);
        using var cts = new CancellationTokenSource();

        var cancelledRequest = service.HandleDataQualityGapAsync(gap, ct: cts.Token);
        await gateway.FirstCallEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        var act = async () => await cancelledRequest;
        await act.Should().ThrowAsync<OperationCanceledException>();

        gateway.ReleaseFirstCall();
        await service.HandleDataQualityGapAsync(gap).WaitAsync(TimeSpan.FromSeconds(5));

        gateway.Calls.Should().Be(2);
        var executions = history.GetRecentExecutions(10);
        executions.Should().HaveCount(2);
        executions.Should().ContainSingle(execution => execution.Status == ExecutionStatus.Cancelled);
        executions.Should().ContainSingle(execution => execution.Status == ExecutionStatus.Completed);
        executions.Should().Contain(execution =>
            execution.AutoRemediationLastOutcome == AutoRemediationOutcome.Cancelled.ToString());
    }

    [Fact]
    public async Task ReconnectionGap_UsesConfiguredThresholdAndProviderCooldown()
    {
        var gateway = new FakeGateway();
        var history = new BackfillExecutionHistory();
        var service = new AutoGapRemediationService(
            gateway,
            history,
            policy: new AutoGapRemediationPolicy(
                MinimumGapDuration: TimeSpan.FromMinutes(2),
                MinimumGapSize: 1,
                SymbolCooldown: TimeSpan.Zero,
                ProviderCooldown: TimeSpan.FromMinutes(5),
                MaxConcurrentRemediations: 2,
                DefaultProvider: "stooq"));

        var reconnectedAt = DateTimeOffset.UtcNow;
        await service.HandleReconnectionGapAsync(
            new ReconnectionGap("live-provider", reconnectedAt.AddSeconds(-30), reconnectedAt, 1),
            ["AAPL", "MSFT"]);

        gateway.Calls.Should().Be(0, "a sub-threshold reconnection must not start a backfill");

        var qualifyingGap = new ReconnectionGap("live-provider", reconnectedAt.AddMinutes(-3), reconnectedAt, 1);
        await service.HandleReconnectionGapAsync(qualifyingGap, ["AAPL", "MSFT"]);
        await service.HandleReconnectionGapAsync(qualifyingGap, ["AAPL", "MSFT"]);

        gateway.Calls.Should().Be(1, "the shared provider cooldown suppresses repeated reconnects");
        gateway.Requests.Should().ContainSingle().Which.Provider.Should().Be("composite");
        history.GetRecentExecutions(10).Should().ContainSingle()
            .Which.AutoRemediationSla!.TriggerSource.Should().Be(AutoRemediationTriggerSource.ReconnectionGap);
    }

    [Fact]
    public async Task ProviderCooldown_NormalizesProviderNameAcrossSymbolsAndRetainedEvidence()
    {
        var gateway = new FakeGateway();
        var history = new BackfillExecutionHistory();
        var service = new AutoGapRemediationService(
            gateway,
            history,
            policy: new AutoGapRemediationPolicy(
                MinimumGapDuration: TimeSpan.FromMinutes(1),
                MinimumGapSize: 1,
                SymbolCooldown: TimeSpan.Zero,
                ProviderCooldown: TimeSpan.FromMinutes(30),
                MaxConcurrentRemediations: 2,
                DefaultProvider: "stooq"));

        await service.HandleQualityAlertAsync(new QualityAlertRemediationSignal(
            Symbol: "AAPL",
            From: new DateOnly(2026, 06, 29),
            To: new DateOnly(2026, 06, 29),
            Provider: " Polygon ",
            AlertId: "dq-provider-001",
            Reason: "missing-close-bar"));
        await service.HandleQualityAlertAsync(new QualityAlertRemediationSignal(
            Symbol: "MSFT",
            From: new DateOnly(2026, 06, 29),
            To: new DateOnly(2026, 06, 29),
            Provider: "polygon",
            AlertId: "dq-provider-002",
            Reason: "missing-close-bar"));

        gateway.Calls.Should().Be(1);
        gateway.Requests.Should().ContainSingle().Which.Provider.Should().Be("polygon");

        var execution = history.GetRecentExecutions(10).Should().ContainSingle().Subject;
        execution.AutoRemediationIdempotencyKey.Should().Be("AAPL|polygon|2026-06-29|2026-06-29");
        execution.AutoRemediationSla.Should().NotBeNull();
        execution.AutoRemediationSla!.Provider.Should().Be("polygon");
    }

    [Fact]
    public async Task TransientFailure_AllowsRetryForSameIdempotencyKey()
    {
        var gateway = new FakeGateway
        {
            Handler = call =>
            {
                if (call == 1)
                {
                    throw new HttpRequestException("Temporary upstream outage");
                }

                return new BackfillResult(
                    Success: true,
                    Provider: "stooq",
                    Symbols: new[] { "MSFT" },
                    From: new DateOnly(2026, 03, 20),
                    To: new DateOnly(2026, 03, 20),
                    BarsWritten: 5,
                    StartedUtc: DateTimeOffset.UtcNow.AddSeconds(-3),
                    CompletedUtc: DateTimeOffset.UtcNow);
            }
        };

        var history = new BackfillExecutionHistory();
        var service = new AutoGapRemediationService(
            gateway,
            history,
            policy: new AutoGapRemediationPolicy(
                MinimumGapDuration: TimeSpan.FromMinutes(1),
                MinimumGapSize: 1,
                SymbolCooldown: TimeSpan.Zero,
                ProviderCooldown: TimeSpan.Zero,
                MaxConcurrentRemediations: 2,
                DefaultProvider: "stooq"));

        var scanResult = new StorageGapAnalysisResult
        {
            FromDate = new DateOnly(2026, 03, 20),
            ToDate = new DateOnly(2026, 03, 20),
            Granularity = DataGranularity.Daily,
            SymbolGaps =
            {
                ["MSFT"] = new SymbolGapInfo
                {
                    Symbol = "MSFT",
                    FromDate = new DateOnly(2026, 03, 20),
                    ToDate = new DateOnly(2026, 03, 20),
                    HasGaps = true,
                    GapDates = { new DateOnly(2026, 03, 20) }
                }
            }
        };

        await service.HandleGapAnalysisResultAsync(scanResult);
        await service.HandleGapAnalysisResultAsync(scanResult);

        gateway.Calls.Should().Be(2);
        history.GetRecentExecutions(10).Should().Contain(e => e.AutoRemediationLastOutcome == "FailedTransient");
        history.GetRecentExecutions(10).Should().Contain(e => e.AutoRemediationLastOutcome == "Completed");
    }

    [Fact]
    public async Task Scenario_MultiSymbolGapScan_BatchesDeterministicRequestAndHistory()
    {
        var gateway = new FakeGateway();
        var history = new BackfillExecutionHistory();
        var service = new AutoGapRemediationService(
            gateway,
            history,
            policy: new AutoGapRemediationPolicy(
                MinimumGapDuration: TimeSpan.FromMinutes(1),
                MinimumGapSize: 1,
                SymbolCooldown: TimeSpan.Zero,
                ProviderCooldown: TimeSpan.Zero,
                MaxConcurrentRemediations: 2,
                DefaultProvider: "stooq"));

        var gapDate = new DateOnly(2026, 06, 29);
        var laterGapDate = gapDate.AddDays(7);
        var scanResult = new StorageGapAnalysisResult
        {
            FromDate = gapDate,
            ToDate = laterGapDate,
            Granularity = DataGranularity.Daily,
            SymbolGaps =
            {
                ["msft"] = BuildGap("msft", gapDate, laterGapDate),
                ["AAPL"] = BuildGap("AAPL", gapDate)
            }
        };

        await service.HandleGapAnalysisResultAsync(scanResult, provider: "polygon");

        gateway.Requests.Should().HaveCount(2);
        var request = gateway.Requests.Should().ContainSingle(r => r.From == gapDate && r.To == gapDate).Subject;
        request.Provider.Should().Be("polygon");
        request.Symbols.Should().Equal("AAPL", "MSFT");
        request.From.Should().Be(gapDate);
        request.To.Should().Be(gapDate);

        var execution = history.GetRecentExecutions(10)
            .Should()
            .ContainSingle(e => e.FromDate == gapDate && e.ToDate == gapDate)
            .Subject;
        execution.Symbols.Should().Equal("AAPL", "MSFT");
        execution.Status.Should().Be(ExecutionStatus.Completed);
        execution.Statistics.TotalSymbols.Should().Be(2);
        execution.Statistics.SuccessfulSymbols.Should().Be(2);
        execution.AutoRemediationIdempotencyKey.Should().Be("AAPL,MSFT|polygon|2026-06-29|2026-06-29");
        execution.AutoRemediationTriggerReason.Should().Contain("scan:Daily:1");
        execution.AutoRemediationTriggerReason.Should().Contain("scan:Daily:2");
        execution.AutoRemediationSla.Should().NotBeNull();
        execution.AutoRemediationSla!.TriggerSource.Should().Be(AutoRemediationTriggerSource.GapAnalyzerScan);
        execution.AutoRemediationSla.Provider.Should().Be("polygon");
        execution.AutoRemediationSla.Tier.Should().Be(BackfillRemediationSlaTier.Standard);
        execution.AutoRemediationSla.RequiresOwnerAssignment.Should().BeFalse();
        execution.AutoRemediationSla.DownstreamWorkflow.Should().Be("unassigned");
        execution.Warnings.Should().BeEmpty("SLA metadata must be typed, not smuggled through warnings");
    }

    [Fact]
    public async Task Scenario_CriticalQualityAlert_RetainsSameBusinessDaySlaMetadata()
    {
        var gateway = new FakeGateway();
        var history = new BackfillExecutionHistory();
        var service = new AutoGapRemediationService(
            gateway,
            history,
            policy: new AutoGapRemediationPolicy(
                MinimumGapDuration: TimeSpan.FromMinutes(1),
                MinimumGapSize: 1,
                SymbolCooldown: TimeSpan.Zero,
                ProviderCooldown: TimeSpan.Zero,
                MaxConcurrentRemediations: 2,
                DefaultProvider: "stooq"),
            slaPolicy: new BackfillRemediationSlaPolicy(
                StandardWindow: TimeSpan.FromHours(48),
                SameBusinessDayWindow: TimeSpan.FromHours(8)));

        await service.HandleQualityAlertAsync(new QualityAlertRemediationSignal(
            Symbol: "SPY",
            From: new DateOnly(2026, 06, 29),
            To: new DateOnly(2026, 06, 29),
            Provider: "polygon",
            AlertId: "dq-001",
            Reason: "missing-close-bar",
            GapSize: 1,
            Severity: "Critical",
            DownstreamWorkflow: "accounting"));

        var execution = history.GetRecentExecutions(10).Should().ContainSingle().Subject;
        execution.Symbols.Should().Equal("SPY");
        execution.Status.Should().Be(ExecutionStatus.Completed);
        execution.AutoRemediationTriggerReason.Should().Be("alert:dq-001:missing-close-bar");
        execution.AutoRemediationSla.Should().NotBeNull();
        execution.AutoRemediationSla!.TriggerSource.Should().Be(AutoRemediationTriggerSource.QualityAlert);
        execution.AutoRemediationSla.Provider.Should().Be("polygon");
        execution.AutoRemediationSla.Tier.Should().Be(BackfillRemediationSlaTier.SameBusinessDay);
        execution.AutoRemediationSla.RequiresOwnerAssignment.Should().BeTrue();
        execution.AutoRemediationSla.DownstreamWorkflow.Should().Be("accounting");
        execution.AutoRemediationSla.ReasonCode.Should().Be("CriticalWorkflow");
        execution.AutoRemediationSla.DueAtUtc.Should().BeAfter(DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task EvaluateRemediationSla_CriticalFailedAlert_ReturnsOverdueOwnerEscalation()
    {
        var gateway = new FakeGateway
        {
            Handler = _ => throw new HttpRequestException("Polygon outage")
        };
        var history = new BackfillExecutionHistory();
        var service = new AutoGapRemediationService(
            gateway,
            history,
            policy: new AutoGapRemediationPolicy(
                MinimumGapDuration: TimeSpan.FromMinutes(1),
                MinimumGapSize: 1,
                SymbolCooldown: TimeSpan.Zero,
                ProviderCooldown: TimeSpan.Zero,
                MaxConcurrentRemediations: 2,
                DefaultProvider: "stooq"),
            slaPolicy: new BackfillRemediationSlaPolicy(
                StandardWindow: TimeSpan.FromHours(48),
                SameBusinessDayWindow: TimeSpan.FromMinutes(15)));

        await service.HandleQualityAlertAsync(new QualityAlertRemediationSignal(
            Symbol: "spy",
            From: new DateOnly(2026, 06, 29),
            To: new DateOnly(2026, 06, 29),
            Provider: "polygon",
            AlertId: "dq-002",
            Reason: "missing-close-bar",
            GapSize: 1,
            Severity: "Critical",
            DownstreamWorkflow: "Accounting Close"));

        var snapshot = service.EvaluateRemediationSla(DateTimeOffset.UtcNow.AddMinutes(30));

        snapshot.Total.Should().Be(1);
        snapshot.OverdueCount.Should().Be(1);
        snapshot.RequiresOwnerAssignmentCount.Should().Be(1);

        var item = snapshot.Items.Should().ContainSingle().Subject;
        item.Status.Should().Be(BackfillRemediationSlaStatus.Overdue);
        item.ExecutionStatus.Should().Be(ExecutionStatus.Failed);
        item.LastOutcome.Should().Be(AutoRemediationOutcome.FailedTransient.ToString());
        item.Tier.Should().Be(BackfillRemediationSlaTier.SameBusinessDay);
        item.RequiresOwnerAssignment.Should().BeTrue();
        item.DownstreamWorkflow.Should().Be("accounting close");
        item.ReasonCode.Should().Be("CriticalWorkflow");
        item.Provider.Should().Be("polygon");
        item.Symbols.Should().Equal("SPY");
        item.IdempotencyKey.Should().Be("SPY|polygon|2026-06-29|2026-06-29");
        item.TimeRemaining.Should().BeLessThan(TimeSpan.Zero);
    }

    [Fact]
    public async Task EvaluateRemediationSla_CompletedAlert_DoesNotCountAsOverdue()
    {
        var gateway = new FakeGateway();
        var history = new BackfillExecutionHistory();
        var service = new AutoGapRemediationService(
            gateway,
            history,
            policy: new AutoGapRemediationPolicy(
                MinimumGapDuration: TimeSpan.FromMinutes(1),
                MinimumGapSize: 1,
                SymbolCooldown: TimeSpan.Zero,
                ProviderCooldown: TimeSpan.Zero,
                MaxConcurrentRemediations: 2,
                DefaultProvider: "stooq"),
            slaPolicy: new BackfillRemediationSlaPolicy(
                StandardWindow: TimeSpan.FromHours(48),
                SameBusinessDayWindow: TimeSpan.FromMinutes(15)));

        await service.HandleQualityAlertAsync(new QualityAlertRemediationSignal(
            Symbol: "SPY",
            From: new DateOnly(2026, 06, 29),
            To: new DateOnly(2026, 06, 29),
            Provider: "polygon",
            AlertId: "dq-003",
            Reason: "missing-close-bar",
            GapSize: 1,
            Severity: "Critical",
            DownstreamWorkflow: "Accounting"));

        var snapshot = service.EvaluateRemediationSla(DateTimeOffset.UtcNow.AddMinutes(30));

        snapshot.Total.Should().Be(1);
        snapshot.OverdueCount.Should().Be(0);
        snapshot.DueSoonCount.Should().Be(0);
        snapshot.RequiresOwnerAssignmentCount.Should().Be(0);

        var item = snapshot.Items.Should().ContainSingle().Subject;
        item.Status.Should().Be(BackfillRemediationSlaStatus.Completed);
        item.ExecutionStatus.Should().Be(ExecutionStatus.Completed);
        item.RequiresOwnerAssignment.Should().BeTrue();
        item.TimeRemaining.Should().BeLessThan(TimeSpan.Zero);
    }

    [Fact]
    public void EvaluateRemediationSla_LegacyWarningMetadata_StillProducesSlaItem()
    {
        var gateway = new FakeGateway();
        var history = new BackfillExecutionHistory();
        var service = new AutoGapRemediationService(gateway, history);

        var dueAt = DateTimeOffset.UtcNow.AddHours(-1);
        history.AddExecution(new BackfillExecutionLog
        {
            ScheduleId = "auto-gap-remediation",
            Trigger = ExecutionTrigger.AutoRemediation,
            Status = ExecutionStatus.Running,
            FromDate = new DateOnly(2026, 06, 29),
            ToDate = new DateOnly(2026, 06, 29),
            Symbols = { "SPY" },
            Warnings =
            {
                "provider=polygon",
                "sla-tier=SameBusinessDay",
                $"sla-due-utc={dueAt:O}",
                "sla-requires-owner=true",
                "downstream-workflow=accounting",
                "sla-reason=CriticalWorkflow"
            }
        });

        var snapshot = service.EvaluateRemediationSla();

        var item = snapshot.Items.Should().ContainSingle(
            "pre-upgrade executions with warning-based SLA metadata must still surface").Subject;
        item.Tier.Should().Be(BackfillRemediationSlaTier.SameBusinessDay);
        item.Status.Should().Be(BackfillRemediationSlaStatus.Overdue);
        item.Provider.Should().Be("polygon");
        item.RequiresOwnerAssignment.Should().BeTrue();
        item.ReasonCode.Should().Be("CriticalWorkflow");
    }

    [Theory]
    [InlineData(true, AutoRemediationOutcome.Completed, ExecutionStatus.Completed)]
    [InlineData(false, AutoRemediationOutcome.FailedPermanent, ExecutionStatus.Failed)]
    public async Task RequestDataQualityGapAsync_ReturnsTruthfulExactRequestOutcome(
        bool success,
        AutoRemediationOutcome expectedOutcome,
        ExecutionStatus expectedStatus)
    {
        var startedAt = new DateTimeOffset(2026, 7, 10, 14, 0, 0, TimeSpan.Zero);
        var gateway = new FakeGateway
        {
            Handler = _ => new BackfillResult(
                Success: success,
                Provider: "polygon",
                Symbols: ["AAPL"],
                From: new DateOnly(2026, 7, 10),
                To: new DateOnly(2026, 7, 10),
                BarsWritten: success ? 10 : 0,
                StartedUtc: startedAt,
                CompletedUtc: startedAt.AddSeconds(2),
                Error: success ? null : "Provider rejected the request.")
        };
        var history = new BackfillExecutionHistory();
        using var service = new AutoGapRemediationService(
            gateway,
            history,
            policy: new AutoGapRemediationPolicy(
                MinimumGapDuration: TimeSpan.FromMinutes(1),
                MinimumGapSize: 1,
                SymbolCooldown: TimeSpan.Zero,
                ProviderCooldown: TimeSpan.Zero,
                MaxConcurrentRemediations: 1,
                DefaultProvider: "stooq"));
        var gap = new QualityDataGap(
            Symbol: "aapl",
            EventType: "Trade",
            GapStart: new DateTimeOffset(2026, 07, 10, 13, 35, 00, TimeSpan.Zero),
            GapEnd: new DateTimeOffset(2026, 07, 10, 13, 42, 00, TimeSpan.Zero),
            Duration: TimeSpan.FromMinutes(7),
            MissedSequenceStart: 10,
            MissedSequenceEnd: 20,
            EstimatedMissedEvents: 11,
            Severity: QualityGapSeverity.Significant,
            PossibleCause: "provider interruption");

        var result = await service.RequestDataQualityGapAsync(gap, " Polygon ");

        result.Outcome.Should().Be(expectedOutcome);
        var recorded = history.GetRecentExecutions(10).Should().ContainSingle().Which;
        recorded.Status.Should().Be(expectedStatus);
        recorded.AutoRemediationLastOutcome.Should().Be(expectedOutcome.ToString());
        recorded.Statistics.SuccessfulSymbols.Should().Be(success ? 1 : 0);
        result.Provider.Should().Be("polygon");
        result.From.Should().Be(new DateOnly(2026, 07, 10));
        result.To.Should().Be(new DateOnly(2026, 07, 10));
        result.IdempotencyKey.Should().Be("AAPL|polygon|2026-07-10|2026-07-10");
        gateway.Requests.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Provider = "polygon",
            Symbols = new[] { "AAPL" },
            From = new DateOnly(2026, 07, 10),
            To = new DateOnly(2026, 07, 10)
        });
    }

    // ── integrity disclosure for sub-threshold reconnection gaps ──────────────

    [Fact]
    public async Task RequestReconnectionGapAsync_BelowRemediationFloor_DisclosesSkippedWindowOnTape()
    {
        var gateway = new FakeGateway();
        var publisher = new TestMarketEventPublisher();
        using var service = new AutoGapRemediationService(
            gateway,
            new BackfillExecutionHistory(),
            policy: SkipFloorPolicy(),
            integrityPublisher: publisher);
        var reconnectedAt = new DateTimeOffset(2026, 08, 24, 14, 30, 45, TimeSpan.Zero);
        var disconnectedAt = reconnectedAt.AddSeconds(-30);
        var gap = new ReconnectionGap("polygon", disconnectedAt, reconnectedAt, ReconnectAttempts: 1);

        var outcome = await service.RequestReconnectionGapAsync(gap, ["AAPL", "MSFT"]);

        outcome.Should().Be(AutoRemediationOutcome.Skipped);
        gateway.Calls.Should().Be(0, "the marker discloses the hole; it must not trigger remediation");
        publisher.PublishedEvents.Should().HaveCount(2);
        publisher.PublishedEvents.Should().OnlyContain(e => e.Type == MarketEventType.Integrity);
        publisher.PublishedEvents.Should().OnlyContain(e => e.Source == "polygon",
            "the marker must carry the real provider whose feed dropped");
        publisher.PublishedEvents.Select(e => e.Symbol).Should().BeEquivalentTo(["AAPL", "MSFT"]);
        var integrity = publisher.PublishedEvents[0].Payload.Should().BeOfType<IntegrityEvent>().Subject;
        integrity.ErrorCode.Should().Be(1009);
        integrity.Description.Should().Contain("below remediation floor");
        integrity.Description.Should().Contain(disconnectedAt.ToString("O"));
        integrity.Description.Should().Contain(reconnectedAt.ToString("O"));
    }

    [Fact]
    public async Task RequestReconnectionGapAsync_AboveRemediationFloor_DoesNotPublishSkipMarker()
    {
        var gateway = new FakeGateway();
        var publisher = new TestMarketEventPublisher();
        using var service = new AutoGapRemediationService(
            gateway,
            new BackfillExecutionHistory(),
            policy: SkipFloorPolicy(),
            integrityPublisher: publisher);
        var gap = new ReconnectionGap(
            "polygon",
            DateTimeOffset.UtcNow.AddMinutes(-10),
            DateTimeOffset.UtcNow,
            ReconnectAttempts: 1);

        var outcome = await service.RequestReconnectionGapAsync(gap, ["AAPL"]);

        outcome.Should().Be(AutoRemediationOutcome.Completed);
        publisher.PublishedEvents.Should().BeEmpty(
            "a remediated gap is not a coverage hole and must not be falsely disclosed as one");
    }

    [Fact]
    public async Task RequestReconnectionGapAsync_MarkerPublishFailure_FailsOpenAndStillSkips()
    {
        var gateway = new FakeGateway();
        var publisher = new ThrowingMarketEventPublisher();
        using var service = new AutoGapRemediationService(
            gateway,
            new BackfillExecutionHistory(),
            policy: SkipFloorPolicy(),
            integrityPublisher: publisher);
        var gap = new ReconnectionGap(
            "polygon",
            DateTimeOffset.UtcNow.AddSeconds(-30),
            DateTimeOffset.UtcNow,
            ReconnectAttempts: 1);

        var outcome = AutoRemediationOutcome.None;
        var act = async () => outcome = await service.RequestReconnectionGapAsync(gap, ["AAPL"]);

        await act.Should().NotThrowAsync("integrity disclosure must fail open around the remediation path");
        outcome.Should().Be(AutoRemediationOutcome.Skipped);
        publisher.Attempts.Should().BeGreaterThan(0, "the publish must actually have been attempted");
    }

    private static AutoGapRemediationPolicy SkipFloorPolicy() => new(
        MinimumGapDuration: TimeSpan.FromMinutes(2),
        MinimumGapSize: 1,
        SymbolCooldown: TimeSpan.Zero,
        ProviderCooldown: TimeSpan.Zero,
        MaxConcurrentRemediations: 1,
        DefaultProvider: "composite");

    private sealed class FakeGateway : IBackfillExecutionGateway
    {
        public int Calls { get; private set; }
        public List<AppBackfillRequest> Requests { get; } = new();
        public Func<int, BackfillResult>? Handler { get; init; }

        public Task<BackfillResult> RunAsync(AppBackfillRequest request, CancellationToken ct = default)
        {
            Calls++;
            Requests.Add(request);

            if (Handler is not null)
            {
                return Task.FromResult(Handler(Calls));
            }

            return Task.FromResult(new BackfillResult(
                Success: true,
                Provider: request.Provider,
                Symbols: request.Symbols.ToArray(),
                From: request.From,
                To: request.To,
                BarsWritten: 10,
                StartedUtc: DateTimeOffset.UtcNow.AddSeconds(-2),
                CompletedUtc: DateTimeOffset.UtcNow));
        }
    }

    private sealed class FirstCallBlockingGateway : IBackfillExecutionGateway
    {
        private readonly TaskCompletionSource<bool> _releaseFirstCall =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public TaskCompletionSource<bool> FirstCallEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Calls => Volatile.Read(ref _calls);

        public async Task<BackfillResult> RunAsync(
            AppBackfillRequest request,
            CancellationToken ct = default)
        {
            var call = Interlocked.Increment(ref _calls);
            if (call == 1)
            {
                FirstCallEntered.TrySetResult(true);
                await _releaseFirstCall.Task.WaitAsync(ct);
            }

            return new BackfillResult(
                Success: true,
                Provider: request.Provider,
                Symbols: request.Symbols.ToArray(),
                From: request.From,
                To: request.To,
                BarsWritten: 10,
                StartedUtc: DateTimeOffset.UtcNow.AddSeconds(-2),
                CompletedUtc: DateTimeOffset.UtcNow);
        }

        public void ReleaseFirstCall() => _releaseFirstCall.TrySetResult(true);
    }

    private static DataQualityMonitoringService CreateQualityServiceWithShortGapThreshold() =>
        new(new DataQualityMonitoringConfig
        {
            GapAnalyzerConfig = new GapAnalyzerConfig { GapThresholdSeconds = 1 }
        });

    private static void PublishLiveGap(DataQualityMonitoringService quality)
    {
        var timestamp = new DateTimeOffset(2026, 07, 10, 14, 00, 00, TimeSpan.Zero);
        quality.ProcessTrade("AAPL", timestamp, 150m, 100m, sequence: 1, provider: "stooq");
        quality.ProcessTrade("AAPL", timestamp.AddMinutes(5), 150m, 100m, sequence: 2, provider: "stooq");
    }

    private static SymbolGapInfo BuildGap(string symbol, params DateOnly[] gapDates)
    {
        var info = new SymbolGapInfo
        {
            Symbol = symbol,
            FromDate = gapDates.Min(),
            ToDate = gapDates.Max(),
            HasGaps = true
        };

        info.GapDates.AddRange(gapDates);
        return info;
    }
}
