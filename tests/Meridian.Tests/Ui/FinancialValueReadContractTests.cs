using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class FinancialValueReadContractTests
{
    [Fact]
    public void ReconciliationComparisons_PreserveExactDecimalTextAndMissingValuesAlongsideLegacyNumbers()
    {
        var comparison = new ReconciliationBreakMeasureDto(ReconciliationBreakMeasureKindDto.Value,
            9007199254740993.125m, 9007199254740993.126m, 0.001m, 0.0000000000000000000000000001m, "USD");
        var row = new ReconciliationBreakQueueItem("case-exact", "run-exact", "Exact cash", ReconciliationBreakCategory.AmountMismatch,
            ReconciliationBreakQueueStatus.Open, 9007199254740993.125m, "Retained comparison", null,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, null, null, null, null,
            ToleranceBand: 0.0000000000000000000000000001m, Measures: [comparison]);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(row, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var root = document.RootElement;
        root.GetProperty("varianceExact").GetString().Should().Be("9007199254740993.125");
        root.GetProperty("toleranceBandExact").GetString().Should().Be("0.0000000000000000000000000001");
        var measure = root.GetProperty("measures")[0];
        measure.GetProperty("expectedExact").GetString().Should().Be("9007199254740993.125");
        measure.GetProperty("actualExact").GetString().Should().Be("9007199254740993.126");
        measure.GetProperty("varianceExact").GetString().Should().Be("0.001");
        measure.GetProperty("toleranceExact").GetString().Should().Be("0.0000000000000000000000000001");
        measure.GetProperty("expected").GetDecimal().Should().Be(comparison.Expected);
        root.GetProperty("variance").GetDecimal().Should().Be(row.Variance);

        var unavailable = new ReconciliationBreakMeasureDto(ReconciliationBreakMeasureKindDto.Value,
            null, null, null, null, "USD", "No retained pair");
        unavailable.ExpectedExact.Should().BeNull();
        unavailable.ActualExact.Should().BeNull();
        unavailable.VarianceExact.Should().BeNull();
        unavailable.ToleranceExact.Should().BeNull();
    }

    [Fact]
    public void TrialBalance_PreservesExactDecimalTextAlongsideLegacyNumericFields()
    {
        var row = new LedgerPeriodTrialBalanceLineDto("Cash", "Asset", null, null,
            9007199254740993.125m, 0.001m, 9007199254740993.124m, 2);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(row, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        document.RootElement.GetProperty("balanceExact").GetString().Should().Be("9007199254740993.124");
        document.RootElement.GetProperty("debitTotalExact").GetString().Should().Be("9007199254740993.125");
        document.RootElement.GetProperty("creditTotalExact").GetString().Should().Be("0.001");
        document.RootElement.GetProperty("balance").GetDecimal().Should().Be(row.Balance);
    }

    [Fact]
    public void WorkstationBalance_UsesInvariantExactText()
    {
        var row = new LedgerTrialBalanceLine("Cash", "Asset", null, null, 12345678901234567890.12345678m, 1);
        row.BalanceExact.Should().Be(row.Balance.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void RunJournal_PreservesInvariantExactTotalsAndLegacyNumbers()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var row = new LedgerJournalLine(Guid.Empty, DateTimeOffset.UnixEpoch, "Journal totals",
                9007199254740993.0100m, 9007199254740993.0101m, 2);
            var zero = row with { TotalDebits = 0m, TotalCredits = 0.00m };
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(new[] { row, zero }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

            var totals = document.RootElement[0];
            totals.GetProperty("totalDebitsExact").GetString().Should().Be("9007199254740993.0100");
            totals.GetProperty("totalCreditsExact").GetString().Should().Be("9007199254740993.0101");
            totals.GetProperty("totalDebits").GetDecimal().Should().Be(row.TotalDebits);
            totals.GetProperty("totalCredits").GetDecimal().Should().Be(row.TotalCredits);

            var zeros = document.RootElement[1];
            zeros.GetProperty("totalDebitsExact").GetString().Should().Be("0");
            zeros.GetProperty("totalCreditsExact").GetString().Should().Be("0.00");
            zeros.GetProperty("totalDebits").GetDecimal().Should().Be(0m);
            zeros.GetProperty("totalCredits").GetDecimal().Should().Be(0m);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void RunJournal_RoundTripsExactTotalsAndReadsLegacyRows()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var legacy = JsonSerializer.Deserialize<LedgerJournalLine>(
            """{"totalDebits":9007199254740993.0100,"totalCredits":0.0001,"lineCount":2,"description":"Test"}""", options)!;

        var result = JsonSerializer.Deserialize<LedgerJournalLine>(JsonSerializer.Serialize(legacy, options), options)!;
        result.TotalDebitsExact.Should().Be("9007199254740993.0100");
        result.TotalCreditsExact.Should().Be("0.0001");
        (result with { TotalCredits = 1.20m }).TotalCreditsExact.Should().Be("1.20");
    }

    [Theory]
    [InlineData("totalDebitsExact", "123.46")]
    [InlineData("totalCreditsExact", "invalid")]
    public void RunJournal_RejectsContradictoryExactTotals(string field, string value)
    {
        var json = $$"""{"totalDebits":123.45,"totalCredits":123.45,"{{field}}":"{{value}}"}""";
        var read = () => JsonSerializer.Deserialize<LedgerJournalLine>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void TradingPosition_RetainsSourcePrecisionWithoutChangingLegacyDisplay()
    {
        var row = new WorkstationTradingPositionRow("AAPL", "AAPL", "Long", "1", "10.12", "11.12", "—", "$1.00", "$11.12",
            AveragePriceExact: "10.12345678", MarkPriceExact: "11.12345678", UnrealizedPnlExact: "1", ExposureExact: "11.12345678");
        row.AveragePrice.Should().Be("10.12");
        row.AveragePriceExact.Should().Be("10.12345678");
        row.Currency.Should().BeNull("a display glyph does not establish a currency code");
    }
}
