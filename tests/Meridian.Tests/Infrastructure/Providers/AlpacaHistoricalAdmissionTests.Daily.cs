using FluentAssertions;
using Meridian.Infrastructure.Adapters.Alpaca;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class AlpacaHistoricalAdmissionTests
{
    [Theory]
    [InlineData(12, 22, "2026-12-22T05:00:00Z", "2026-12-23T04:59:59.9999999Z")]
    [InlineData(7, 2, "2026-07-02T04:00:00Z", "2026-07-03T03:59:59.9999999Z")]
    [InlineData(3, 8, "2026-03-08T05:00:00Z", "2026-03-09T03:59:59.9999999Z")]
    [InlineData(11, 1, "2026-11-01T04:00:00Z", "2026-11-02T04:59:59.9999999Z")]
    public async Task DailyBars_BothInclusiveEndpointsUseNewYorkCalendarBoundaries(int month, int day, string start, string end)
    {
        var handler = new Handler(_ => Ok(Bars(null)));
        using var sut = CreateSut(handler);
        var date = new DateOnly(2026, month, day);
        await sut.GetDailyBarsAsync("AAPL", date, date);
        await sut.GetRawAccountingCloseAsync("AAPL", date, date);
        handler.Requests.Should().HaveCount(2).And.OnlyContain(uri =>
            uri.Query.Contains($"start={start}&end={end}&", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DailyBars_UnboundedEndLeavesTheFeedCutoffToTheProvider()
    {
        var handler = new Handler(_ => Ok(Bars(null)));
        using var sut = CreateSut(handler);
        await sut.GetDailyBarsAsync("AAPL", Session, null);
        handler.Requests.Should().ContainSingle().Which.Query.Should().NotContain("end=");
    }

    private const string Measured = """{"t":"2026-11-05T05:00:00Z","o":25,"h":26,"l":24,"c":25.1,"v":1500,"n":18,"vw":25.02217}""";

    [Theory]
    [InlineData("2026-11-05T00:00:00Z")]
    [InlineData("2026-11-05T04:59:59.9999999Z")]
    [InlineData("2026-11-05T05:00:01Z")]
    [InlineData("2026-11-06T05:00:00Z")]
    public async Task DailyBars_NeitherHistoryNorAccountingCanUseAnotherStartInstant(string instant)
    {
        var bar = Measured.Replace("2026-11-05T05:00:00Z", instant, StringComparison.Ordinal);
        using var sut = CreateSut(new Handler(_ => Ok(Bars(null, bar))));
        var history = () => sut.GetDailyBarsAsync("AAPL", Session, Session);
        var accounting = () => sut.GetRawAccountingCloseAsync("AAPL", Session, Session);
        await history.Should().ThrowAsync<AlpacaHistoricalAdmissionException>();
        await accounting.Should().ThrowAsync<AlpacaHistoricalAdmissionException>();
    }

    [Theory]
    [InlineData("iex", "raw")]
    [InlineData("sip", "all")]
    public async Task DailyBars_MeasurementsSurviveBothPriceProjections(string feed, string adjustment)
    {
        var same = Measured.Replace("05:00:00Z", "00:00:00-05:00", StringComparison.Ordinal)
            .Replace("25.02217", "25.022170", StringComparison.Ordinal);
        using var http = new HttpClient(new Handler(_ => Ok(Bars(null, Measured, same))));
        using var sut = new AlpacaHistoricalDataProvider("key", "secret", feed, adjustment, httpClient: http);
        var adjusted = (await sut.GetAdjustedDailyBarsAsync("AAPL", Session, Session)).Should().ContainSingle().Subject;
        var window = (await sut.GetDailyBarsAsync("AAPL", Session, Session)).Should().ContainSingle().Subject.AggregateWindow;
        window.Should().NotBeNull().And.Be(adjusted.AggregateWindow);
        window!.StartUtc.Should().Be(Start.AddHours(-10));
        window.Feed.Should().Be(feed);
        window.TradeCount.Should().Be(18);
        window.Vwap.Should().Be(25.02217m);
        window.VolumeSession.Should().BeNull();
        window.PriceSession.Should().BeNull();
        window.VwapSession.Should().BeNull();
    }

    [Fact]
    public async Task DailyBars_PreviousShapeDoesNotCertifyMissingMeasurementsAsZero()
    {
        using var sut = CreateSut(new Handler(_ => Ok(Bars(null, Bar("2026-11-05", 25m)))));
        var window = (await sut.GetDailyBarsAsync("AAPL", Session, Session)).Single().AggregateWindow!;
        window.Feed.Should().Be("iex");
        window.TradeCount.Should().BeNull();
        window.Vwap.Should().BeNull();
    }

    [Fact]
    public async Task DailyBars_ReversedRangeAndBlankCursorCannotShowCompleteness()
    {
        var handler = new Handler(_ => Ok(Bars("", Measured)));
        using var sut = CreateSut(handler);
        var reversed = () => sut.GetDailyBarsAsync("AAPL", Session.AddDays(1), Session);
        await reversed.Should().ThrowAsync<ArgumentException>();
        handler.Requests.Should().BeEmpty();
        var act = () => sut.GetDailyBarsAsync("AAPL", Session, Session);
        await act.Should().ThrowAsync<AlpacaHistoricalAdmissionException>();
    }

    [Theory]
    [InlineData("18", "19")]
    [InlineData("25.02217", "25.02218")]
    [InlineData(",\"n\":18", "")]
    public async Task DailyBars_ChangesBeyondOhlcvConflictAcrossPages(string before, string after)
    {
        using var sut = CreateSut(new Handler(request => Ok(IsContinuation(request)
            ? Bars(null, Measured.Replace(before, after, StringComparison.Ordinal))
            : Bars("next", Measured))));
        var act = () => sut.GetDailyBarsAsync("AAPL", Session, Session);
        (await act.Should().ThrowAsync<AlpacaHistoricalAdmissionException>()).Which.Rejection
            .Should().Be(AlpacaHistoricalRejection.ConflictingObservation);
    }

    [Theory]
    [InlineData("18", "-1")]
    [InlineData("18", "1.5")]
    [InlineData("18", "2147483648")]
    [InlineData("25.02217", "-1")]
    [InlineData("25.02217", "\"25\"")]
    [InlineData("26,\"l\"", "25,\"l\"")]
    [InlineData("24,\"c\"", "25.01,\"c\"")]
    [InlineData("05:00:00Z", "05:00:00")]
    [InlineData("05:00:00Z", "05:00:00.000000001Z")]
    [InlineData("18", "null")]
    [InlineData("25.02217", "null")]
    public async Task DailyBars_CannotRepairContradictoryOrMalformedPricesAndMeasurements(string before, string after)
    {
        using var sut = CreateSut(new Handler(_ => Ok(Bars(null, Measured.Replace(before, after, StringComparison.Ordinal)))));
        var act = () => sut.GetDailyBarsAsync("AAPL", Session, Session);
        await act.Should().ThrowAsync<AlpacaHistoricalAdmissionException>();
    }
}
