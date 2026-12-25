using FluentAssertions;
using Meridian.Execution.Services;
using Meridian.Risk.Rules;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Ui;

/// <summary>
/// The daily loss limit on the operator risk surface: configured, inactive or breached, measured the
/// way the enforced rule measures it.
/// </summary>
public sealed class RiskRuleRuntimeDailyLossStatusTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 12, 24);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-risk-dailyloss-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(-100, "Healthy", false, 10)]
    [InlineData(-850, "Observe", false, 85)]
    [InlineData(-1_000, "Constrained", true, 100)]
    [InlineData(-1_500, "Constrained", true, 150)]
    [InlineData(250, "Healthy", false, 0)]
    public async Task Status_ComparesTheDaysLossWithTheLimit_AsTheRuleDoes(
        int dailyPnl, string state, bool breached, int utilization)
    {
        var service = BuildService(new DailyLossLimitOptions { MaxDailyLoss = 1_000m },
            new FixedDailyPnl(DailyPnlMeasurement.Measured(Today, dailyPnl, DateTimeOffset.UtcNow)));

        var status = await service.GetStatusAsync("DailyLossLimit");

        status.Should().NotBeNull();
        status!.State.Should().Be(state);
        status.IsBreached.Should().Be(breached);
        status.Threshold.Should().Be("1000");
        status.CurrentValue.Should().Be(Math.Max(0, -dailyPnl).ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
        status.UtilizationPercent.Should().Be(utilization);
        status.Severity.Should().Be("Error");
        if (breached)
            status.Summary.Should().Contain("2026-12-24").And.Contain("reduce");
    }

    [Fact]
    public async Task Status_WhenTheDayCannotBeMeasured_IsConstrainedButNotBreached()
    {
        var service = BuildService(new DailyLossLimitOptions { MaxDailyLoss = 1_000m },
            new FixedDailyPnl(DailyPnlMeasurement.Unmeasurable(Today, "AAPL has no live mark.")));

        var status = (await service.GetStatusAsync("dailylosslimit"))!;

        status.State.Should().Be("Constrained", "the rule refuses every opening order while the day is unmeasurable");
        status.IsBreached.Should().BeFalse();
        status.CurrentValue.Should().Be("unmeasurable");
        status.Summary.Should().Contain("AAPL has no live mark.");
    }

    [Fact]
    public async Task Status_WithoutALimit_IsReportedOnlyAsAnInactiveControl()
    {
        var service = BuildService(new DailyLossLimitOptions(), new FixedDailyPnl(DailyPnlMeasurement.Measured(Today, -5_000m, DateTimeOffset.UtcNow)));

        (await service.GetAllStatusesAsync()).Should().NotContain(static status => status.RuleName == "DailyLossLimit");
        service.GetInactiveControls().Should().ContainSingle(static control => control.RuleName == "DailyLossLimit");
        service.GetConfig("DailyLossLimit")!.MaxDailyLoss.Should().BeNull();
    }

    [Fact]
    public async Task Status_WhereTheHostDoesNotComposeTheRule_IsAbsent_AndItsConfigIsUnknown()
    {
        var service = BuildService(options: null, source: null);

        (await service.GetAllStatusesAsync()).Should().NotContain(static status => status.RuleName == "DailyLossLimit");
        service.GetConfig("DailyLossLimit").Should().BeNull();
        (await service.UpdateConfigAsync("DailyLossLimit", new RiskRuleConfigUpdateRequest(), "ops")).Should().BeNull();
    }

    [Fact]
    public async Task Status_WithAnUnenforceableLimit_SaysTheRuleIsNotRunning()
    {
        var services = new ServiceCollection();
        services.AddSingleton<DailyLossLimitOptions>(_ => new DailyLossLimitOptions { MaxDailyLoss = 0m }.Validate());
        var service = new RiskRuleRuntimeService(services.BuildServiceProvider(), NullLogger<RiskRuleRuntimeService>.Instance,
            new RiskRuleRuntimeOptions(Path.Combine(_root, "risk-rules.json")));

        var status = (await service.GetStatusAsync("DailyLossLimit"))!;

        status.State.Should().Be("Observe");
        status.IsBreached.Should().BeFalse();
        status.Summary.Should().Contain("not enforceable");
        service.GetConfig("DailyLossLimit")!.MaxDailyLoss.Should().BeNull();
    }

    [Fact]
    public async Task Config_ReportsTheHostLimit_AndRefusesChangesHere()
    {
        var service = BuildService(new DailyLossLimitOptions { MaxDailyLoss = 2_500m },
            new FixedDailyPnl(DailyPnlMeasurement.Measured(Today, 0m, DateTimeOffset.UtcNow)));

        var config = service.GetConfig("DailyLossLimit")!;
        config.RuleName.Should().Be("DailyLossLimit");
        config.MaxDailyLoss.Should().Be(2_500m);

        var update = () => service.UpdateConfigAsync("DailyLossLimit", new RiskRuleConfigUpdateRequest(Reason: "tighten"), "ops");
        (await update.Should().ThrowAsync<ArgumentOutOfRangeException>()).Which.Message.Should().Contain(DailyLossLimitOptions.SectionName);
        service.GetConfig("DailyLossLimit")!.MaxDailyLoss.Should().Be(2_500m);
    }

    [Fact]
    public async Task Status_QuotesRecentDailyLossRefusals()
    {
        await using var audit = new ExecutionAuditTrailService(
            new ExecutionAuditTrailOptions(Path.Combine(_root, "audit")), NullLogger<ExecutionAuditTrailService>.Instance);
        await audit.RecordAsync(new ExecutionAuditEntry(
            AuditId: Guid.NewGuid().ToString("N"),
            Category: "Order",
            Action: "OrderRejected",
            Outcome: "Rejected",
            OccurredAt: DateTimeOffset.UtcNow,
            Symbol: "AAPL",
            Reason: DailyLossLimitRule.LimitReachedCode,
            Metadata: new Dictionary<string, string>
            {
                ["violation.count"] = "1",
                ["violation.0.rule"] = "DailyLossLimit",
                ["violation.0.code"] = DailyLossLimitRule.LimitReachedCode,
                ["violation.0.message"] = "Daily loss limit reached: 1200.00 lost on 2026-12-24 against a 1000.00 limit."
            },
            Message: "Daily loss limit reached: 1200.00 lost on 2026-12-24 against a 1000.00 limit."));
        var service = BuildService(new DailyLossLimitOptions { MaxDailyLoss = 1_000m },
            new FixedDailyPnl(DailyPnlMeasurement.Measured(Today, -1_200m, DateTimeOffset.UtcNow)), audit);

        var status = (await service.GetStatusAsync("DailyLossLimit"))!;

        status.RecentViolations.Should().ContainSingle().Which.Should().Contain("1200.00 lost");
    }

    private RiskRuleRuntimeService BuildService(
        DailyLossLimitOptions? options, IDailyPnlSource? source, ExecutionAuditTrailService? audit = null)
    {
        var services = new ServiceCollection();
        if (options is not null)
            services.AddSingleton(options);
        if (source is not null)
            services.AddSingleton(source);
        if (audit is not null)
            services.AddSingleton(audit);
        return new RiskRuleRuntimeService(services.BuildServiceProvider(), NullLogger<RiskRuleRuntimeService>.Instance,
            new RiskRuleRuntimeOptions(Path.Combine(_root, "risk-rules.json")));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp directory must not fail the test run.
        }
    }

    private sealed class FixedDailyPnl(DailyPnlMeasurement measurement) : IDailyPnlSource
    {
        public DailyPnlMeasurement Measure() => measurement;
    }
}
