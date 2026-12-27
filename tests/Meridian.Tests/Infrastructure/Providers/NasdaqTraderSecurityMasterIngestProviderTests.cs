using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.NasdaqTrader;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

/// <summary>
/// Nasdaq Trader symbol-directory ingest. Fixtures are synthetic issuers laid out exactly like
/// the public <c>nasdaqlisted.txt</c> / <c>otherlisted.txt</c> files, including the trailer row.
/// </summary>
public sealed class NasdaqTraderSecurityMasterIngestProviderTests
{
    private const string NasdaqListed =
        "Symbol|Security Name|Market Category|Test Issue|Financial Status|Round Lot Size|ETF|NextShares\n" +
        "ZQAC|Zeta Quarry Acquisition Corp. - Class A Common Stock|Q|N|N|100|N|N\n" +
        "ZQACP|Zeta Quarry Acquisition Corp. - Depositary Shares, each Representing a 1/1,000th Interest in a 6.500% Non-Cumulative Preferred Share, Series A|Q|N|N|100|N|N\n" +
        "ZQADR|Zeta Holdings plc - American Depositary Shares|Q|N|N|100|N|N\n" +
        "ZQPF|Zeta Preferred and Income ETF|G|N|N|100|Y|N\n" +
        "ZQTP|Zeta Bancorp - 7.2% Cumulative Trust Preferred Securities|G|N|N|100|N|N\n" +
        "ZZZT|Nasdaq Test Issue Common Stock|Q|Y|N|100|N|N\n" +
        "File Creation Time: 1207202611:01|||||||\n";

    private const string OtherListed =
        "ACT Symbol|Security Name|Exchange|CQS Symbol|ETF|Round Lot Size|Test Issue|NASDAQ Symbol\n" +
        "ZRT|Zeta Realty Trust Common Stock|N|ZRT|N|100|N|ZRT\n" +
        "ZRT$D|Zeta Realty Trust 6.375% Series D Cumulative Redeemable Preferred Stock|N|ZRTpD|N|100|N|ZRT-D\n" +
        "ZRT$E|Zeta Realty Trust Preferred Series E Floating Rate|N|ZRTpE|N|100|N|ZRT-E\n" +
        "ZPL$A|Zeta Partners L.P. 5.25% Class A Preferred Limited Partnership Units, Series 1|N|ZPLpA|N|100|N|ZPL-A\n" +
        "ZSH$B|Zeta Shipping Depository Shares Representing 1/100th Perpetual Preferred Series B|N|ZSHpB|N|100|N|ZSH-B\n" +
        "ZETN|Zeta Leveraged Preferred Stock Index ETN due 2048|P|ZETN|N|100|N|ZETN\n" +
        "ZFND|Zeta Preferred and Income Securities Fund Incorporated|N|ZFND|N|100|N|ZFND\n" +
        "ZNOT|Zeta Corp 5.75% Notes due 2029|N|ZNOT|N|100|N|ZNOT\n" +
        "File Creation Time: 1207202611:01||||||\n";

    [Fact]
    public void Parser_reads_rows_and_converts_the_eastern_trailer_time_to_utc()
    {
        var directory = NasdaqSymbolDirectoryParser.Parse(OtherListed, NasdaqSymbolDirectoryFile.OtherListed);

        directory.Records.Should().HaveCount(8);
        directory.MalformedLineCount.Should().Be(0);
        // 7 December 2026 11:01 EST is 16:01 UTC.
        directory.FileCreatedAtUtc.Should().Be(new DateTimeOffset(2026, 12, 7, 16, 1, 0, TimeSpan.Zero));
    }

    [Fact]
    public void Parser_keeps_act_cqs_and_nasdaq_symbols_for_one_listing()
    {
        var record = NasdaqSymbolDirectoryParser.Parse(OtherListed, NasdaqSymbolDirectoryFile.OtherListed)
            .Records.Single(r => r.ActSymbol == "ZRT$D");

        record.CqsSymbol.Should().Be("ZRTpD");
        record.NasdaqSymbol.Should().Be("ZRT-D");
        record.Symbol.Should().Be("ZRT-D");
        record.ListingExchangeCode.Should().Be("N");
        record.ListingMic.Should().Be("XNYS");
        NasdaqTraderSecurityMasterIngestProvider.ResolveTicker(record).Should().Be("ZRT-PD");
    }

    [Fact]
    public void Parser_marks_nasdaq_listed_rows_with_the_nasdaq_mic_and_flags()
    {
        var directory = NasdaqSymbolDirectoryParser.Parse(NasdaqListed, NasdaqSymbolDirectoryFile.NasdaqListed);

        directory.Records.Should().HaveCount(6);
        directory.Records.Should().OnlyContain(r => r.ListingMic == "XNAS");
        directory.Records.Single(r => r.Symbol == "ZZZT").IsTestIssue.Should().BeTrue();
        directory.Records.Single(r => r.Symbol == "ZQPF").IsEtf.Should().BeTrue();
        NasdaqTraderSecurityMasterIngestProvider.ResolveTicker(directory.Records.Single(r => r.Symbol == "ZQACP"))
            .Should().Be("ZQACP", "Nasdaq-listed preferreds use a five-letter symbol with no series separator");
    }

    [Fact]
    public void Parser_refuses_a_file_without_the_required_header()
    {
        var act = () => NasdaqSymbolDirectoryParser.Parse("Ticker|Name\nABC|Abc Corp\n", NasdaqSymbolDirectoryFile.NasdaqListed);

        act.Should().Throw<InvalidDataException>().WithMessage("*Symbol*");
    }

    [Fact]
    public void Parser_counts_short_rows_as_malformed_instead_of_inventing_fields()
    {
        var directory = NasdaqSymbolDirectoryParser.Parse(
            "ACT Symbol|Security Name|Exchange|CQS Symbol|ETF|Round Lot Size|Test Issue|NASDAQ Symbol\nZRT\n",
            NasdaqSymbolDirectoryFile.OtherListed);

        directory.Records.Should().BeEmpty();
        directory.MalformedLineCount.Should().Be(1);
        directory.FileCreatedAtUtc.Should().BeNull();
    }

    [Theory]
    [InlineData("Zeta Realty Trust 6.375% Series D Cumulative Redeemable Preferred Stock", false, ListedInstrumentKind.PreferredEquity)]
    [InlineData("Zeta Realty Trust Preferred Series E Floating Rate", false, ListedInstrumentKind.PreferredEquity)]
    [InlineData("Zeta Partners L.P. 5.25% Class A Preferred Limited Partnership Units, Series 1", false, ListedInstrumentKind.PreferredEquity)]
    [InlineData("Zeta Bank - Depositary Shares, each Representing a 1/1,000th Interest in a 6.5% Preferred Share, Series A", false, ListedInstrumentKind.PreferredDepositaryShare)]
    [InlineData("Zeta Shipping Depository Shares Representing 1/100th Perpetual Preferred Series B", false, ListedInstrumentKind.PreferredDepositaryShare)]
    [InlineData("Zeta Bancorp - 7.2% Cumulative Trust Preferred Securities", false, ListedInstrumentKind.TrustPreferred)]
    [InlineData("Zeta Capital Trust I", false, ListedInstrumentKind.TrustPreferred)]
    [InlineData("Zeta Holdings plc - American Depositary Shares", false, ListedInstrumentKind.DepositaryReceipt)]
    [InlineData("Zeta Holdings plc - American Depository Shares", false, ListedInstrumentKind.DepositaryReceipt)]
    [InlineData("Zeta Group ADR (Each representing 20 preferred shares)", false, ListedInstrumentKind.DepositaryReceipt)]
    [InlineData("Zeta Leveraged Preferred Stock Index ETN due 2048", false, ListedInstrumentKind.ExchangeTradedNote)]
    [InlineData("Zeta Preferred and Income ETF", true, ListedInstrumentKind.Fund)]
    [InlineData("Zeta Preferred and Income Securities Fund Incorporated", false, ListedInstrumentKind.Unknown)]
    [InlineData("Zeta Capital Corp. - Closed End Fund", false, ListedInstrumentKind.Fund)]
    [InlineData("Zeta Corp 5.75% Notes due 2029", false, ListedInstrumentKind.ExchangeTradedDebt)]
    [InlineData("Zeta Acquisition Corp. - Units, each consisting of one share of Class A Common Stock and one Right", false, ListedInstrumentKind.Unit)]
    [InlineData("Zeta Midstream L.P. Common Units representing Limited Partner Interests", false, ListedInstrumentKind.CommonEquity)]
    [InlineData("Zeta Acquisition Corp. - Warrant", false, ListedInstrumentKind.Warrant)]
    [InlineData("Preferred Zeta Bank - Common Stock", false, ListedInstrumentKind.CommonEquity)]
    [InlineData("Zeta Holdings Limited - Ord Shares", false, ListedInstrumentKind.CommonEquity)]
    public void Classifier_reads_the_instrument_kind_from_the_name(string name, bool isEtf, ListedInstrumentKind expected)
    {
        ListedSecurityNameClassifier.Classify(name, isEtf).Kind.Should().Be(expected);
    }

    [Fact]
    public void Classifier_gives_only_medium_confidence_to_a_bare_preferred_abbreviation()
    {
        var classification = ListedSecurityNameClassifier.Classify("Zeta Corp Pfd", isEtf: false);

        classification.Kind.Should().Be(ListedInstrumentKind.PreferredEquity);
        classification.Confidence.Should().Be(ListedClassificationConfidence.Medium);
    }

    [Fact]
    public void Preferred_scope_creates_only_preferred_like_listings_with_every_alias()
    {
        var batch = NasdaqTraderSecurityMasterIngestProvider.BuildBatch(ParseBoth(), NasdaqTraderIngestScope.Preferred);

        batch.DirectoryRows.Should().Be(14);
        batch.TestIssuesSkipped.Should().Be(1);
        batch.Requests.Select(r => r.Identifiers[0].Value).Should().BeEquivalentTo(
            ["ZQACP", "ZQTP", "ZRT-PD", "ZRT-PE", "ZPL-PA", "ZSH-PB"]);
        batch.OutOfScopeSkipped.Should().Be(batch.DirectoryRows - batch.TestIssuesSkipped - batch.Requests.Count);

        var series = batch.Requests.Single(r => r.Identifiers[0].Value == "ZRT-PD");
        series.AssetClass.Should().Be(SecurityAssetClassNames.Equity);
        series.SourceSystem.Should().Be(NasdaqTraderSecurityMasterIngestProvider.SourceSystem);
        series.EffectiveFrom.Should().Be(new DateTimeOffset(2026, 12, 7, 16, 1, 0, TimeSpan.Zero));
        series.Identifiers.Should().ContainSingle(i => i.IsPrimary && i.Kind == SecurityIdentifierKind.Ticker);
        series.Identifiers.Where(i => i.Kind == SecurityIdentifierKind.ProviderSymbol)
            .Select(i => (i.Provider, i.Value))
            .Should().BeEquivalentTo(new (string?, string)[]
            {
                (NasdaqTraderSecurityMasterIngestProvider.NasdaqIntegratedProvider, "ZRT-D"),
                (NasdaqTraderSecurityMasterIngestProvider.ActProvider, "ZRT$D"),
                (NasdaqTraderSecurityMasterIngestProvider.CqsProvider, "ZRTpD")
            });
        series.AssetSpecificTerms.GetProperty("classification").GetString().Should().Be("Other",
            "the Equity contract needs prospectus terms before a security can be classified Preferred");
        series.AssetSpecificTerms.GetProperty("otherClassification").GetString()
            .Should().Be(NasdaqTraderSecurityMasterIngestProvider.PreferredStockLabel);
        series.CommonTerms.GetProperty("primaryListingMic").GetString().Should().Be("XNYS");
    }

    [Theory]
    [InlineData("ZQTP", NasdaqTraderSecurityMasterIngestProvider.TrustPreferredLabel)]
    [InlineData("ZQACP", NasdaqTraderSecurityMasterIngestProvider.PreferredDepositaryShareLabel)]
    [InlineData("ZSH-PB", NasdaqTraderSecurityMasterIngestProvider.PreferredDepositaryShareLabel)]
    [InlineData("ZPL-PA", NasdaqTraderSecurityMasterIngestProvider.PreferredStockLabel)]
    public void Each_preferred_like_kind_keeps_its_own_label(string ticker, string label)
    {
        var batch = NasdaqTraderSecurityMasterIngestProvider.BuildBatch(ParseBoth(), NasdaqTraderIngestScope.Preferred);

        var terms = batch.Requests.Single(r => r.Identifiers[0].Value == ticker).AssetSpecificTerms;
        terms.GetProperty("classification").GetString().Should().Be("Other");
        terms.GetProperty("otherClassification").GetString().Should().Be(label);
    }

    [Fact]
    public void A_bare_preferred_abbreviation_is_labelled_unconfirmed()
    {
        var label = NasdaqTraderSecurityMasterIngestProvider.OtherClassificationLabel(
            ListedSecurityNameClassifier.Classify("Zeta Corp Pfd", isEtf: false));

        label.Should().Be(NasdaqTraderSecurityMasterIngestProvider.UnconfirmedPreferredLabel);
    }

    [Fact]
    public void Equity_scope_adds_common_and_depositary_receipts_but_never_funds_notes_or_unknowns()
    {
        var batch = NasdaqTraderSecurityMasterIngestProvider.BuildBatch(ParseBoth(), NasdaqTraderIngestScope.Equity);

        var tickers = batch.Requests.Select(r => r.Identifiers[0].Value).ToArray();
        tickers.Should().Contain(["ZQAC", "ZRT", "ZQADR", "ZRT-PD"]);
        tickers.Should().NotContain(["ZQPF", "ZETN", "ZFND", "ZNOT", "ZZZT"]);
        batch.Requests.Single(r => r.Identifiers[0].Value == "ZQADR").AssetSpecificTerms
            .TryGetProperty("classification", out _).Should().BeFalse();
    }

    [Fact]
    public void Every_request_uses_only_declared_equity_terms()
    {
        var declared = new[] { "shareClass", "votingRightsCat", "classification", "otherClassification", "preferredTerms", "convertibleTerms" };
        var batch = NasdaqTraderSecurityMasterIngestProvider.BuildBatch(ParseBoth(), NasdaqTraderIngestScope.Equity);

        batch.Requests.SelectMany(r => r.AssetSpecificTerms.EnumerateObject().Select(p => p.Name))
            .Should().OnlyContain(name => declared.Contains(name));
    }

    [Fact]
    public async Task FetchAllAsync_downloads_both_files_over_https()
    {
        using var handler = new StubHandler(request => request.RequestUri!.AbsolutePath.EndsWith("nasdaqlisted.txt", StringComparison.Ordinal)
            ? Text(NasdaqListed)
            : Text(OtherListed));
        using var client = new HttpClient(handler);
        using var provider = new NasdaqTraderSecurityMasterIngestProvider(NullLogger<NasdaqTraderSecurityMasterIngestProvider>.Instance, client);

        var batch = await provider.FetchAllAsync(NasdaqTraderIngestScope.Preferred);

        batch.Requests.Should().HaveCount(6);
        handler.Requested.Should().BeEquivalentTo(
            "https://www.nasdaqtrader.com/dynamic/SymDir/nasdaqlisted.txt",
            "https://www.nasdaqtrader.com/dynamic/SymDir/otherlisted.txt");
    }

    [Fact]
    public async Task FetchAllAsync_refuses_a_directory_cut_short_before_its_trailer()
    {
        var truncated = OtherListed[..OtherListed.IndexOf("File Creation Time", StringComparison.Ordinal)];
        using var handler = new StubHandler(request => request.RequestUri!.AbsolutePath.EndsWith("nasdaqlisted.txt", StringComparison.Ordinal)
            ? Text(NasdaqListed)
            : Text(truncated));
        using var client = new HttpClient(handler);
        using var provider = new NasdaqTraderSecurityMasterIngestProvider(NullLogger<NasdaqTraderSecurityMasterIngestProvider>.Instance, client);

        await Assert.ThrowsAsync<InvalidDataException>(() => provider.FetchAllAsync());
    }

    [Fact]
    public async Task FetchAllAsync_surfaces_an_http_failure_without_returning_a_partial_universe()
    {
        using var handler = new StubHandler(request => request.RequestUri!.AbsolutePath.EndsWith("nasdaqlisted.txt", StringComparison.Ordinal)
            ? Text(NasdaqListed)
            : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        using var client = new HttpClient(handler);
        using var provider = new NasdaqTraderSecurityMasterIngestProvider(NullLogger<NasdaqTraderSecurityMasterIngestProvider>.Instance, client);

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => provider.FetchAllAsync());

        failure.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    private static IReadOnlyList<NasdaqSymbolDirectory> ParseBoth() =>
    [
        NasdaqSymbolDirectoryParser.Parse(NasdaqListed, NasdaqSymbolDirectoryFile.NasdaqListed),
        NasdaqSymbolDirectoryParser.Parse(OtherListed, NasdaqSymbolDirectoryFile.OtherListed)
    ];

    private static HttpResponseMessage Text(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested.Add(request.RequestUri!.ToString());
            return Task.FromResult(respond(request));
        }
    }
}
