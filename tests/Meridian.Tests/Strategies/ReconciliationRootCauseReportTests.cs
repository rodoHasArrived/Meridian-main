using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;

namespace Meridian.Tests.Strategies;

public sealed class ReconciliationRootCauseReportTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 14, 0, 0, TimeSpan.Zero);

    private static ReconciliationBreakQueueItem Case(
        string breakId,
        string? rootCause,
        ReconciliationBreakQueueStatus status = ReconciliationBreakQueueStatus.Open,
        string? counterparty = null,
        string? source = null,
        string? lineageId = null)
        => new(breakId, "run-1", "Statement", ReconciliationBreakCategory.CashMismatch, status, 10m,
            "Cash variance", "ops-1", Start, Start, Counterparty: counterparty, SourceSystem: source)
        {
            RootCauseCode = rootCause,
            Lineage = lineageId is null
                ? null
                : new ReconciliationBreakLineageDto(lineageId, "scope-1", $"{lineageId}-occ", 1, "Observed",
                    Start, Start, Start, "run-1")
        };

    [Fact]
    public void Cases_are_counted_per_root_cause_with_recurrences_and_repeat_counterparties_and_sources()
    {
        var report = ReconciliationRootCauseReport.Build(
        [
            Case("b1", "FxRateSource", counterparty: "Broker A", source: "custodian-feed", lineageId: "lin-1"),
            Case("b2", "fxratesource", ReconciliationBreakQueueStatus.Resolved, counterparty: " broker a ", source: "custodian-feed", lineageId: "lin-1"),
            Case("b3", "FxRateSource", ReconciliationBreakQueueStatus.InReview, counterparty: "Broker B", source: "fx-vendor", lineageId: "lin-2"),
            Case("b4", "TradeBookingError", counterparty: "Broker B"),
            Case("b5", null),
            Case("b6", "  ")
        ]);

        report.Select(row => row.RootCauseCode).Should().Equal("FxRateSource", "TradeBookingError", "Unassigned");

        var fx = report[0];
        fx.CaseCount.Should().Be(3, "root-cause codes compare case-insensitively");
        fx.ActiveCaseCount.Should().Be(2, "the resolved case is not active");
        fx.RecurringLineageCount.Should().Be(1, "only lin-1 produced more than one case");
        fx.RepeatCounterparties.Should().ContainSingle()
            .Which.Should().Be(new ReconciliationRootCauseRepeatDto("Broker A", 2));
        fx.RepeatSourceSystems.Should().ContainSingle()
            .Which.Should().Be(new ReconciliationRootCauseRepeatDto("custodian-feed", 2));

        report[1].RepeatCounterparties.Should().BeEmpty("a single case is not a repeat");
        report[2].CaseCount.Should().Be(2, "blank root causes are grouped as Unassigned and listed last");
    }

    [Fact]
    public void An_empty_queue_reports_no_root_causes()
        => ReconciliationRootCauseReport.Build([]).Should().BeEmpty();
}
