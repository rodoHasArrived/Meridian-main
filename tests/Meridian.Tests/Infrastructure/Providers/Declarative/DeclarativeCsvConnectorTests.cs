using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.ProviderSdk.Declarative;
using Xunit;
using static Meridian.Tests.Infrastructure.Providers.Declarative.DeclarativeConnectorFixtures;

namespace Meridian.Tests.Infrastructure.Providers.Declarative;

/// <summary>
/// A previously unknown vendor that publishes delimited files is added through configuration
/// only, and its rows pass the same financial admission rules as JSON rows.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DeclarativeCsvConnectorTests
{
    private static readonly DateOnly From = new(2026, 1, 5);
    private static readonly DateOnly To = new(2026, 1, 9);

    /// <summary>A synthetic vendor that serves one CSV file per instrument, authenticated by query parameter.</summary>
    public const string TabulaDefinition = """
        {
          "schemaVersion": 1,
          "connectorId": "tabula-prices",
          "displayName": "Tabula Prices",
          "connectorVersion": "1.0.0",
          "transport": "rest",
          "baseUrl": "https://files.tabula.example",
          "authentication": { "type": "query", "secretReference": "tabula-key", "name": "apikey" },
          "historicalBars": {
            "path": "/daily/{{symbol}}.csv",
            "query": { "from": "{{startDate}}", "to": "{{endDate}}" },
            "responseFormat": "csv",
            "fields": {
              "date": "Date", "open": "Open", "high": "High", "low": "Low", "close": "Close", "volume": "Volume",
              "currency": "Currency"
            },
            "semantics": { "priceBasis": "raw", "interval": "daily", "timestampMeaning": "sessionDate", "currency": "USD", "markets": ["US"] }
          }
        }
        """;

    private const string GoodCsv =
        "\uFEFFDate,Open,High,Low,Close,Adj Close,Volume,Currency,Note\r\n" +
        "2026-01-05,100.00,102.50,99.50,101.25,100.9,1000000,USD,\"first, session\"\r\n" +
        "\r\n" +
        "2026-01-06,101.25,103.00,100.00,102.00,101.7,1200000,USD,\"quoted \"\"note\"\"\"\r\n";

    [Fact]
    public async Task CsvVendor_IsAddedThroughConfiguration_AndAdmitsBarsWithItsDeclaredSemantics()
    {
        var handler = new StubHandler(_ => Csv(GoodCsv));
        using var runtime = Runtime(handler, ("tabula-key", "tabula-synthetic-key-1"));
        var (providers, report) = runtime.CreateProviders(
            [Instance("tabula-us", definitionPath: "tabula.json")], readDefinition: Definitions(("tabula.json", TabulaDefinition)));
        report.Failures.Should().BeEmpty();
        using var provider = providers.Single();

        var acquisition = await provider.AcquireAsync("AAPL", From, To);

        acquisition.Outcome.Should().Be("complete");
        acquisition.RowsReceived.Should().Be(2, "the blank line is not a record and the header is not a row");
        acquisition.Bars.Should().HaveCount(2);
        acquisition.Bars.Should().OnlyContain(b => b.Source == "tabula-us" && b.PriceBasis == HistoricalPriceBasis.Raw && b.Symbol == "AAPL");
        acquisition.Bars[0].Close.Should().Be(101.25m, "the declared Close column is read, never the unmapped Adj Close column");
        acquisition.Bars[1].Volume.Should().Be(1_200_000);
        var request = handler.Requests.Single().Uri;
        request.AbsolutePath.Should().Be("/daily/AAPL.csv");
        request.Query.Should().Contain("from=2026-01-05").And.Contain("apikey=tabula-synthetic-key-1");
        provider.Description.Should().NotContain("tabula-synthetic-key-1");
    }

    [Fact]
    public async Task EmptyCell_IsAMissingValue_NeverZero_AndOtherRowsAreStillAdmitted()
    {
        var csv = "Date,Open,High,Low,Close,Volume,Currency\n" +
                  "2026-01-05,100,102,99,101,1000,USD\n" +
                  "2026-01-06,101,103,100,,1200,USD\n" +
                  "2026-01-07,102,104,101,103,,USD\n";
        using var runtime = Runtime(new StubHandler(_ => Csv(csv)), ("tabula-key", "k"));
        using var provider = Activate(runtime);

        var acquisition = await provider.AcquireAsync("AAPL", From, To);

        acquisition.Outcome.Should().Be("partial");
        acquisition.Bars.Select(b => b.SessionDate).Should().Equal(new DateOnly(2026, 1, 5));
        acquisition.Rejections.Should().HaveCount(2).And.OnlyContain(r => r.Code == "missing-field");
        acquisition.Rejections.Select(r => r.Detail).Should().Contain(d => d.Contains("never treated as zero"));
    }

    [Fact]
    public async Task RowInAnotherCurrency_IsRefused()
    {
        var csv = "Date,Open,High,Low,Close,Volume,Currency\n" +
                  "2026-01-05,100,102,99,101,1000,USD\n" +
                  "2026-01-06,101,103,100,102,1200,EUR\n";
        using var runtime = Runtime(new StubHandler(_ => Csv(csv)), ("tabula-key", "k"));
        using var provider = Activate(runtime);

        var acquisition = await provider.AcquireAsync("AAPL", From, To);

        acquisition.Bars.Should().ContainSingle();
        acquisition.Rejections.Should().ContainSingle(r => r.Code == "currency-mismatch");
    }

    [Theory]
    [InlineData("Date,Open,High,Low,Price,Volume,Currency\n2026-01-05,100,102,99,101,1000,USD\n", "no column 'Close'")]
    [InlineData("Date,Open,High,Low,Close,Close,Volume,Currency\n2026-01-05,100,102,99,101,101,1000,USD\n", "more than once")]
    [InlineData("Date,Open,High,Low,Close,Volume,Currency\n2026-01-05,100,102,99,101,1000\n", "ragged")]
    [InlineData("Date,Open,High,Low,Close,Volume,Currency\n2026-01-05,\"100,102,99,101,1000,USD\n", "not terminated")]
    [InlineData("<html><body>Service temporarily unavailable</body></html>", "no column")]
    [InlineData("", "no header row")]
    public async Task UnreadableTable_IsRefusedAsAWhole_WithAStructuralCode(string csv, string reason)
    {
        using var runtime = Runtime(new StubHandler(_ => Csv(csv)), ("tabula-key", "k"));
        using var provider = Activate(runtime);

        var act = () => provider.AcquireAsync("AAPL", From, To);

        var thrown = await act.Should().ThrowAsync<DeclarativeResponseRejectedException>();
        thrown.Which.Message.Should().Contain(reason);
        thrown.Which.Acquisition!.Bars.Should().BeEmpty();
        thrown.Which.Acquisition.Rejections.Should().ContainSingle()
            .Which.Code.Should().Be("malformed-response", "health attributes structural refusals to shape drift");
    }

    [Fact]
    public async Task HeaderOnly_IsAnEmptyAnswer_NotAFailure()
    {
        using var runtime = Runtime(new StubHandler(_ => Csv("Date,Open,High,Low,Close,Volume,Currency\n")), ("tabula-key", "k"));
        using var provider = Activate(runtime);

        var acquisition = await provider.AcquireAsync("AAPL", From, To);

        acquisition.Outcome.Should().Be("empty");
        acquisition.Bars.Should().BeEmpty();
    }

    [Fact]
    public async Task TabDelimitedVendor_UsesTheDeclaredDelimiter()
    {
        var definition = TabulaDefinition.Replace("\"responseFormat\": \"csv\",", "\"responseFormat\": \"csv\", \"csv\": { \"delimiter\": \"\\t\" },", StringComparison.Ordinal);
        var tsv = "Date\tOpen\tHigh\tLow\tClose\tVolume\tCurrency\n2026-01-05\t100\t102\t99\t101\t1000\tUSD\n";
        using var runtime = Runtime(new StubHandler(_ => Csv(tsv)), ("tabula-key", "k"));
        using var provider = Activate(runtime, definition);

        var bars = await provider.GetDailyBarsAsync("AAPL", From, To);

        bars.Should().ContainSingle().Which.Close.Should().Be(101m);
    }

    [Theory]
    [InlineData("\"responseFormat\": \"csv\",", "\"responseFormat\": \"csv\", \"rowsPath\": \"$.data\",", "historicalBars.rowsPath", "not-applicable")]
    [InlineData("\"responseFormat\": \"csv\",", "\"responseFormat\": \"csv\", \"pagination\": { \"type\": \"cursor\", \"cursorPath\": \"$.next\", \"cursorParameter\": \"c\" },", "historicalBars.pagination", "not-applicable")]
    [InlineData("\"responseFormat\": \"csv\",", "\"responseFormat\": \"csv\", \"csv\": { \"delimiter\": \"#\" },", "historicalBars.csv.delimiter", "unsupported-value")]
    [InlineData("\"responseFormat\": \"csv\",", "\"responseFormat\": \"xml\",", "historicalBars.responseFormat", "unsupported-value")]
    [InlineData("\"close\": \"Close\"", "\"close\": \"Cl\\\"ose\"", "historicalBars.fields.close", "invalid-column")]
    [InlineData("\"close\": \"Close\"", "\"close\": \"Close,Adj\"", "historicalBars.fields.close", "invalid-column")]
    [InlineData("\"volume\": \"Volume\",", "", "historicalBars.fields.volume", "required")]
    public void InvalidCsvDefinition_IsRefusedWithAnActionableDiagnostic(string find, string replace, string path, string code)
    {
        var parsed = DeclarativeConnectorDocument.Parse(TabulaDefinition.Replace(find, replace, StringComparison.Ordinal));

        parsed.IsValid.Should().BeFalse();
        parsed.Diagnostics.Should().Contain(d => d.Path == path && d.Code == code);
    }

    [Fact]
    public void CsvOptions_RequireTheCsvFormat_AndJsonDefinitionsKeepTheirExportedShape()
    {
        var withOptions = AcmeDefinition.Replace("\"rowsPath\": \"$.data\",", "\"rowsPath\": \"$.data\", \"csv\": { \"delimiter\": \";\" },", StringComparison.Ordinal);
        DeclarativeConnectorDocument.Parse(withOptions).Diagnostics.Should().Contain(d => d.Path == "historicalBars.csv" && d.Code == "not-applicable");

        var json = DeclarativeConnectorDocument.Parse(AcmeDefinition);
        json.IsValid.Should().BeTrue();
        json.Spec!.ResponseFormat.Should().Be(DeclarativeResponseFormat.Json);
        DeclarativeConnectorDocument.Export(json.Definition!).Should().NotContain("responseFormat").And.NotContain("\"csv\"",
            "definitions that do not use the new properties export, and therefore fingerprint, exactly as before");
    }

    [Fact]
    public void CsvDefinition_ExportsWithoutCredentials_AndHasAStableRevision()
    {
        var first = DeclarativeConnectorDocument.Parse(TabulaDefinition);
        var second = DeclarativeConnectorDocument.Parse(DeclarativeConnectorDocument.Export(first.Definition!));

        first.IsValid.Should().BeTrue();
        second.Spec!.Revision.Should().Be(first.Spec!.Revision);
        first.Spec.CsvColumns.Select(c => (c.Key, c.Value)).Should().Contain(("close", "Close"));
        DeclarativeConnectorDocument.Export(first.Definition!).Should().Contain("\"secretReference\": \"tabula-key\"").And.NotContain("apikey=");
    }

    [Fact]
    public async Task Preview_RunsCsvSamplesThroughProductionAdmission()
    {
        var result = await DeclarativeConnectorPreview.RunAsync(new DeclarativeConnectorPreviewRequest(TabulaDefinition, "AAPL", From, To, [GoodCsv]));

        result.Valid.Should().BeTrue();
        result.Outcome.Should().Be("complete");
        result.Bars.Should().HaveCount(2);
        result.Requests!.Single().Url.Should().Contain("apikey=***").And.NotContain("tabula-key=");
    }

    [Fact]
    public void Converter_PresentsMappedCellsAsStrings_EmptyCellsAsNull_AndIgnoresUnmappedColumns()
    {
        var columns = new[] { new KeyValuePair<string, string>("date", "Date"), new KeyValuePair<string, string>("close", "Close") };
        var ok = DeclarativeCsv.TryConvert(Encoding.UTF8.GetBytes("Secret,Date,Close\nx1,2026-01-05, 101.5 \nx2,2026-01-06,\n"), ',', columns, 10,
            out var json, out var error);

        ok.Should().BeTrue(error);
        using var document = JsonDocument.Parse(json);
        var rows = document.RootElement.EnumerateArray().ToArray();
        rows.Should().HaveCount(2);
        rows[0].GetProperty("close").GetString().Should().Be("101.5");
        rows[1].GetProperty("close").ValueKind.Should().Be(JsonValueKind.Null);
        Encoding.UTF8.GetString(json).Should().NotContain("x1", "unmapped columns are never carried forward");
    }

    [Fact]
    public void Converter_RefusesInvalidUtf8_AndRecordsBeyondTheLimit()
    {
        var columns = new[] { new KeyValuePair<string, string>("date", "Date") };
        DeclarativeCsv.TryConvert(new byte[] { 0x44, 0x61, 0xFF, 0x0A }, ',', columns, 10, out _, out var utf8).Should().BeFalse();
        utf8.Should().Contain("UTF-8");

        DeclarativeCsv.TryConvert(Encoding.UTF8.GetBytes("Date\n2026-01-05\n2026-01-06\n"), ',', columns, 1, out _, out var limit).Should().BeFalse();
        limit.Should().Contain("more than 1 records");
    }

    private static HttpResponseMessage Csv(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/csv") };

    private static DeclarativeHistoricalDataProvider Activate(DeclarativeConnectorRuntime runtime, string? definition = null)
    {
        var (providers, report) = runtime.CreateProviders(
            [Instance("tabula-us", definitionPath: "tabula.json")], readDefinition: Definitions(("tabula.json", definition ?? TabulaDefinition)));
        report.Failures.Should().BeEmpty();
        return providers.Single();
    }
}
