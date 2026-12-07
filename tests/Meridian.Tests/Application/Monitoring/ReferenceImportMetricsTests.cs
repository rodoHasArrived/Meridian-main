using FluentAssertions;
using Meridian.Application.Commands;
using Meridian.Application.Monitoring;
using Meridian.Infrastructure.Adapters.NasdaqTrader;
using Xunit;

namespace Meridian.Tests.Application.Monitoring;

public sealed class ReferenceImportMetricsTests
{
    [Fact]
    public void A_clean_run_counts_rows_and_moves_the_last_success_time()
    {
        var source = $"test-reference-{Guid.NewGuid():N}";
        var completedAt = new DateTimeOffset(2026, 12, 7, 21, 0, 0, TimeSpan.Zero);

        PrometheusMetrics.RecordReferenceImport(source, imported: 12, skipped: 3, failed: 0, completedAt);

        PrometheusMetrics.ReferenceImportRowsValue(source, "imported").Should().Be(12);
        PrometheusMetrics.ReferenceImportRowsValue(source, "skipped").Should().Be(3);
        PrometheusMetrics.ReferenceImportLastSuccessValue(source).Should().Be(completedAt.ToUnixTimeSeconds());
    }

    [Fact]
    public void A_run_with_failed_rows_leaves_the_last_success_time_where_it_was()
    {
        var source = $"test-reference-{Guid.NewGuid():N}";
        var firstSuccess = new DateTimeOffset(2026, 12, 7, 21, 0, 0, TimeSpan.Zero);
        PrometheusMetrics.RecordReferenceImport(source, 5, 0, 0, firstSuccess);

        PrometheusMetrics.RecordReferenceImport(source, 4, 0, 1, firstSuccess.AddDays(1));

        PrometheusMetrics.ReferenceImportRowsValue(source, "failed").Should().Be(1);
        PrometheusMetrics.ReferenceImportLastSuccessValue(source).Should().Be(firstSuccess.ToUnixTimeSeconds());
    }

    [Theory]
    [InlineData("preferred", NasdaqTraderIngestScope.Preferred)]
    [InlineData("EQUITY", NasdaqTraderIngestScope.Equity)]
    public void Nasdaq_trader_cli_scope_accepts_its_documented_values(string value, NasdaqTraderIngestScope expected)
    {
        SecurityMasterCommands.TryParseNasdaqTraderScope(value, out var scope).Should().BeTrue();
        scope.Should().Be(expected);
    }

    [Fact]
    public void Nasdaq_trader_cli_scope_rejects_anything_else()
    {
        SecurityMasterCommands.TryParseNasdaqTraderScope("all", out _).Should().BeFalse();
    }
}
