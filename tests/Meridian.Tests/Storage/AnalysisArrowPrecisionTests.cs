using System.Globalization;
using System.Numerics;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using FluentAssertions;
using Meridian.Storage.Export;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>Real JSONL-to-IPC scenarios: exact financial numbers, missingness and atomic rejection.</summary>
public sealed class AnalysisArrowPrecisionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian_arrow_{Guid.NewGuid():N}");
    private string Source => Path.Combine(_root, "source");
    private string Output => Path.Combine(_root, "output");

    public AnalysisArrowPrecisionTests() => Directory.CreateDirectory(Source);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task ExportAsync_LargeAmountsAndFractionalLots_RetainsExactDecimal128Values()
    {
        // USD amount and instrument units are separate fields; no FX or aggregation is implied.
        await WriteAsync(
            "{\"Amount\":9007199254740993.125,\"Quantity\":0.00000001,\"Currency\":\"USD\"}",
            "{\"Amount\":-12.50,\"Quantity\":1,\"Currency\":\"EUR\"}");

        var result = await ExportAsync();
        result.Success.Should().BeTrue(result.Error);
        using var batch = await ReadAsync(result);
        var amounts = batch.Column("Amount").Should().BeOfType<Decimal128Array>().Subject;
        amounts.Scale.Should().Be(3);
        amounts.GetValue(0).Should().Be(9007199254740993.125m);
        amounts.GetValue(1).Should().Be(-12.50m);
        Coefficient(amounts, 0, 16).Should().Be(BigInteger.Parse("9007199254740993125", CultureInfo.InvariantCulture));
        Coefficient(amounts, 1, 16).Should().Be(new BigInteger(-12500));
        var quantities = batch.Column("Quantity").Should().BeOfType<Decimal128Array>().Subject;
        quantities.GetValue(0).Should().Be(0.00000001m);
        quantities.GetValue(1).Should().Be(1m);
        ((StringArray)batch.Column("Currency")).GetString(1).Should().Be("EUR");
        batch.Schema.Metadata["meridian.numericEncoding"].Should().Be("exact-clr-decimal-v1");
    }

    [Fact]
    public async Task ExportAsync_LargestNotionalAndSmallestFractionInOneColumn_UsesDecimal256()
    {
        await WriteAsync(
            "{\"Amount\":79228162514264337593543950335}",
            "{\"Amount\":0.0000000000000000000000000001}",
            "{\"Amount\":-79228162514264337593543950335}",
            "{\"Amount\":null}");

        var result = await ExportAsync();
        result.Success.Should().BeTrue(result.Error);
        using var batch = await ReadAsync(result);
        var amounts = batch.Column("Amount").Should().BeOfType<Decimal256Array>().Subject;
        amounts.Precision.Should().Be(57);
        amounts.Scale.Should().Be(28);
        // The integer coefficient oracle checks IPC bytes independently of Arrow's CLR decimal reader.
        var maximum = BigInteger.Parse("79228162514264337593543950335", CultureInfo.InvariantCulture);
        Coefficient(amounts, 0, 32).Should().Be(maximum * BigInteger.Pow(10, 28));
        Coefficient(amounts, 1, 32).Should().Be(BigInteger.One);
        Coefficient(amounts, 2, 32).Should().Be(-maximum * BigInteger.Pow(10, 28));
        amounts.IsNull(3).Should().BeTrue();
    }

    [Fact]
    public async Task ExportAsync_IntegerIdentifiersBeyondBinaryPrecision_RemainInt64WithNulls()
    {
        await WriteAsync(
            "{\"Sequence\":9007199254740993}",
            "{\"Sequence\":9223372036854775807}",
            "{\"Sequence\":-9223372036854775808}",
            "{\"Sequence\":null}");

        var result = await ExportAsync();
        result.Success.Should().BeTrue(result.Error);
        using var batch = await ReadAsync(result);
        var values = batch.Column("Sequence").Should().BeOfType<Int64Array>().Subject;
        values.GetValue(0).Should().Be(9007199254740993L);
        values.GetValue(1).Should().Be(long.MaxValue);
        values.GetValue(2).Should().Be(long.MinValue);
        values.IsNull(3).Should().BeTrue();
    }

    [Theory]
    [InlineData("1e-28", "0.0000000000000000000000000001")]
    [InlineData("-1E-28", "-0.0000000000000000000000000001")]
    [InlineData("12.3400e2", "1234")]
    [InlineData("1.23456789012345678901234567890", "1.2345678901234567890123456789")]
    [InlineData("12345678901234567890.123456789", "12345678901234567890.123456789")]
    [InlineData("-0.0000", "0")]
    public async Task ExportAsync_ExactScientificAndScaledNumbers_PreservesTheirValue(string token, string expected)
    {
        await WriteAsync("{\"Amount\":" + token + "}");
        var result = await ExportAsync();
        result.Success.Should().BeTrue(result.Error);
        using var batch = await ReadAsync(result);
        ((Decimal128Array)batch.Column("Amount")).GetValue(0)
            .Should().Be(decimal.Parse(expected, CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("1e-29")]
    [InlineData("-1e-29")]
    [InlineData("79228162514264337593543950336")]
    [InlineData("12345678901234567890.1234567891")]
    [InlineData("1e1000000000")]
    public async Task ExportAsync_NumberRequiringRoundingOrOverflow_FailsWithoutPublishing(string token)
    {
        await WriteAsync("{\"Amount\":" + token + "}");
        Directory.CreateDirectory(Output);
        var retained = Path.Combine(Output, "retained.txt");
        await File.WriteAllTextAsync(retained, "retain prior evidence");

        var result = await ExportAsync();

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("exactly").And.Contain("Amount");
        result.Files.Should().BeEmpty();
        result.TotalRecords.Should().Be(0);
        Directory.GetFiles(Output, "*", SearchOption.AllDirectories).Should().Equal(retained);
        (await File.ReadAllTextAsync(retained)).Should().Be("retain prior evidence");
    }

    [Fact]
    public async Task ExportAsync_LateFractionAfterNullAndInteger_UsesWholeColumnScaleAndPreservesMissingness()
    {
        await WriteAsync(
            "{\"Amount\":null,\"NeverObserved\":null}",
            "{\"Amount\":2,\"NeverObserved\":null}",
            "{\"Amount\":0.125,\"NeverObserved\":null}",
            "{\"Amount\":0,\"NeverObserved\":null}",
            "{\"NeverObserved\":null}");

        var result = await ExportAsync();
        result.Success.Should().BeTrue(result.Error);
        using var batch = await ReadAsync(result);
        var values = batch.Column("Amount").Should().BeOfType<Decimal128Array>().Subject;
        values.Scale.Should().Be(3);
        values.IsNull(0).Should().BeTrue();
        values.GetValue(1).Should().Be(2m);
        values.GetValue(2).Should().Be(0.125m);
        values.GetValue(3).Should().Be(0m);
        values.IsNull(4).Should().BeTrue();
        batch.Column("NeverObserved").NullCount.Should().Be(5);
    }

    [Theory]
    [InlineData("1", "\"2\"")]
    [InlineData("\"1\"", "2")]
    [InlineData("1", "true")]
    public async Task ExportAsync_IncompatibleColumnTypes_FailsInsteadOfCoercing(string first, string second)
    {
        await WriteAsync("{\"Amount\":" + first + "}", "{\"Amount\":" + second + "}");
        var result = await ExportAsync();
        result.Success.Should().BeFalse();
        result.Error.Should().Contain("Amount").And.Contain("incompatible");
        result.Files.Should().BeEmpty();
        if (Directory.Exists(Output))
            Directory.GetFiles(Output, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task ExportAsync_LateFinancialField_FailsInsteadOfDroppingTheColumn()
    {
        await WriteAsync("{\"Amount\":1}", "{\"Amount\":2,\"Currency\":\"EUR\"}");
        var result = await ExportAsync();
        result.Success.Should().BeFalse();
        result.Error.Should().Contain("Currency").And.Contain("schema");
        result.Files.Should().BeEmpty();
    }

    [Fact]
    public async Task ExportAsync_DuplicateCaseInsensitiveFinancialField_IsRejected()
    {
        await WriteAsync("{\"Amount\":1,\"amount\":2}");
        var result = await ExportAsync();
        result.Success.Should().BeFalse();
        result.Error.Should().Contain("duplicate");
        result.Files.Should().BeEmpty();
    }

    [Fact]
    public async Task ExportAsync_InvalidLaterTimestamp_RemainsVisibleAsText()
    {
        await WriteAsync("{\"ObservedAt\":\"2026-01-03T10:00:00Z\"}", "{\"ObservedAt\":\"unavailable\"}");
        var result = await ExportAsync();
        result.Success.Should().BeTrue(result.Error);
        using var batch = await ReadAsync(result);
        var timestamps = batch.Column("ObservedAt").Should().BeOfType<StringArray>().Subject;
        timestamps.GetString(1).Should().Be("unavailable");
        timestamps.NullCount.Should().Be(0);
    }

    [Fact]
    public async Task WriteInvariantTextTableAsync_AccountingAmountsAndDates_RemainText()
    {
        Directory.CreateDirectory(Output);
        var service = new AnalysisExportService(Source);
        var file = await service.WriteInvariantTextTableAsync(Path.Combine(Output, "ledger.arrow"), ExportFormat.Arrow,
            ["Amount", "PostedAt", "PriceBasis", "IsAdjusted"], [new()
            {
                ["Amount"] = "79228162514264337593543950335", ["PostedAt"] = "2026-01-03T10:00:00Z",
                ["PriceBasis"] = "Raw", ["IsAdjusted"] = "False"
            }]);
        await using var stream = File.OpenRead(file.Path);
        using var reader = new ArrowFileReader(stream);
        using var batch = await reader.ReadRecordBatchAsync(0);
        batch.Schema.FieldsList.Should().OnlyContain(field => field.DataType is StringType);
        ((StringArray)batch.Column("Amount")).GetString(0).Should().Be("79228162514264337593543950335");
    }

    [Fact]
    public async Task WriteInvariantTextTableAsync_TextPriceFields_DoesNotInventBasisCompanions()
    {
        Directory.CreateDirectory(Output);
        var file = await new AnalysisExportService(Source).WriteInvariantTextTableAsync(
            Path.Combine(Output, "text-prices.arrow"), ExportFormat.Arrow,
            ["Open", "PriceBasis"], [new() { ["Open"] = "1.25", ["PriceBasis"] = "Raw" }]);
        await using var stream = File.OpenRead(file.Path);
        using var reader = new ArrowFileReader(stream);
        using var batch = await reader.ReadRecordBatchAsync(0);
        batch.Schema.FieldsList.Select(field => field.Name).Should().Equal("Open", "PriceBasis");
        batch.Schema.FieldsList.Should().OnlyContain(field => field.DataType is StringType);
    }

    [Fact]
    public async Task ExportAsync_InvalidReplacement_PreservesPreviouslyPublishedBytes()
    {
        await WriteAsync("{\"Amount\":9007199254740993.125}");
        var first = await ExportAsync();
        first.Success.Should().BeTrue(first.Error);
        var bytes = await File.ReadAllBytesAsync(first.Files.Single().Path);
        await WriteAsync("{\"Amount\":1e-29}");
        var request = Request();
        request.OverwriteExisting = true;

        var replacement = await new AnalysisExportService(Source).ExportAsync(request);

        replacement.Success.Should().BeFalse();
        (await File.ReadAllBytesAsync(first.Files.Single().Path)).Should().Equal(bytes);
        Directory.GetFiles(Output, "*.tmp", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task ExportAsync_CancelledBeforeRead_PublishesNothing()
    {
        await WriteAsync("{\"Amount\":1.25}");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var act = () => new AnalysisExportService(Source).ExportAsync(Request(), cancellation.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        if (Directory.Exists(Output))
            Directory.GetFiles(Output, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    private Task WriteAsync(params string[] rows) => File.WriteAllLinesAsync(Path.Combine(Source, "SYN.Trade.jsonl"), rows);

    private ExportRequest Request() => new()
    {
        ProfileId = "arrow-feather",
        OutputDirectory = Output,
        EventTypes = ["Trade"],
        Symbols = ["SYN"],
        StartDate = new DateTime(2026, 1, 1),
        EndDate = new DateTime(2026, 1, 5),
        ValidateBeforeExport = false,
        IncludeManifest = false,
        CustomProfile = new ExportProfile
        {
            Id = "exact-arrow-test",
            Name = "Exact Arrow synthetic fixture",
            Format = ExportFormat.Arrow,
            IncludeLoaderScript = false,
            IncludeDataDictionary = false
        }
    };

    private async Task<ExportResult> ExportAsync()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        return await new AnalysisExportService(Source).ExportAsync(Request(), cancellation.Token);
    }

    private static async Task<RecordBatch> ReadAsync(ExportResult result)
    {
        await using var stream = File.OpenRead(result.Files.Single().Path);
        using var reader = new ArrowFileReader(stream);
        return await reader.ReadRecordBatchAsync(0);
    }

    private static BigInteger Coefficient(IArrowArray array, int index, int width) =>
        new(array.Data.Buffers[1].Span.Slice(index * width, width), isUnsigned: false, isBigEndian: false);
}
