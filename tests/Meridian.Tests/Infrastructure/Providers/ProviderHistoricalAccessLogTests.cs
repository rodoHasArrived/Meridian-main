using System.Net;
using System.Text;
using FluentAssertions;
using Meridian.Contracts.Operations;
using Meridian.Infrastructure.Adapters.AlphaVantage;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Tiingo;
using Meridian.Infrastructure.Adapters.TwelveData;
using Meridian.Infrastructure.Contracts;
using Meridian.ProviderSdk;
using Meridian.Tests.TestHelpers;
using NSubstitute;

namespace Meridian.Tests.Infrastructure.Providers;

/// <summary>
/// A vendor's refusal of historical data is kept for the connection whose key was used, apart from the
/// error the caller still sees. Each test uses its own connection label because the log is shared.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ProviderHistoricalAccessLogTests
{
    private static readonly DateOnly From = new(2024, 1, 2);
    private static readonly DateOnly To = new(2024, 1, 3);

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, HistoricalAccessRefusal.CredentialsRefused)]
    [InlineData(HttpStatusCode.PaymentRequired, HistoricalAccessRefusal.PlanLimit)]
    [InlineData(HttpStatusCode.Forbidden, HistoricalAccessRefusal.NotPermitted)]
    public async Task ARefusalAfterAnAnswer_KeepsBothTimes_AndTheErrorIsStillRaised(HttpStatusCode status, HistoricalAccessRefusal expected)
    {
        var label = Label("tiingo");
        var next = Json("[]");
        using var handler = new StubHttpMessageHandler(_ => next);
        using var http = new HttpClient(handler);
        using var provider = ProviderRuntimeProvenance.Attach(new TiingoHistoricalDataProvider("token", http), Context(label));

        await provider.GetDailyBarsAsync("AAPL", From, To);
        var answered = ProviderHistoricalAccessLog.Shared.ForConnection(label).Should().ContainSingle().Subject;
        next = Json("{}", status);
        await FluentActions.Awaiting(() => provider.GetDailyBarsAsync("AAPL", From, To)).Should().ThrowAsync<Exception>();

        answered.IsRefused.Should().BeFalse();
        var refused = ProviderHistoricalAccessLog.Shared.ForConnection(label).Should().ContainSingle().Subject;
        refused.Should().BeEquivalentTo(new { Capability = ProviderCapabilityKind.HistoricalBars, Refusal = expected, answered.AnsweredAt, IsRefused = true });

        next = Json("[]");
        await provider.GetDailyBarsAsync("AAPL", From, To);
        ProviderHistoricalAccessLog.Shared.ForConnection(label).Single().IsRefused.Should().BeFalse("the vendor answered again");
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task AnErrorThatIsNotARefusal_IsNotRecorded(HttpStatusCode status)
    {
        var label = Label("tiingo");
        using var handler = new StubHttpMessageHandler(_ => Json("{}", status));
        using var http = new HttpClient(handler);
        using var provider = ProviderRuntimeProvenance.Attach(new TiingoHistoricalDataProvider("token", http), Context(label));

        try
        {
            await provider.GetDailyBarsAsync("AAPL", From, To);
        }
        catch (InvalidOperationException)
        {
        }

        ProviderHistoricalAccessLog.Shared.ForConnection(label).Should().BeEmpty();
    }

    [Fact]
    public async Task TwelveDataRefusalInsideAnHttp200_IsARefusal_NotAnAnswer()
    {
        var label = Label("twelvedata");
        using var handler = new StubHttpMessageHandler(_ => Json("""{"code":403,"status":"error","message":"no"}"""));
        using var http = new HttpClient(handler);
        using var provider = ProviderRuntimeProvenance.Attach(
            new TwelveDataHistoricalDataProvider("key", http, rateLimiterRegistry: TwelveDataTestBudget.Create()), Context(label));

        await FluentActions.Awaiting(() => provider.GetDailyBarsAsync("AAPL", From, To)).Should().ThrowAsync<Exception>();

        ProviderHistoricalAccessLog.Shared.ForConnection(label).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { AnsweredAt = (DateTimeOffset?)null, Refusal = HistoricalAccessRefusal.NotPermitted, IsRefused = true });
    }

    [Theory]
    [InlineData("Thank you for using Alpha Vantage! This is a premium endpoint.", true)]
    [InlineData("Thank you for using Alpha Vantage! Our standard API rate limit is 25 requests per day. See premium plans.", false)]
    public async Task AlphaVantage_OnlyAPremiumEndpointMessageIsAPlanLimit(string message, bool refused)
    {
        var label = Label("alphavantage");
        using var handler = new StubHttpMessageHandler(_ => Json($$"""{"Information":"{{message}}"}"""));
        using var http = new HttpClient(handler);
        using var provider = ProviderRuntimeProvenance.Attach(
            new AlphaVantageHistoricalDataProvider("key", http, rateLimiterRegistry: AlphaVantageTestBudget.Create()), Context(label));

        await FluentActions.Awaiting(() => provider.GetAdjustedDailyBarsAsync("AAPL", From, To)).Should().ThrowAsync<Exception>();

        var entries = ProviderHistoricalAccessLog.Shared.ForConnection(label);
        if (refused)
            entries.Should().ContainSingle().Which.Refusal.Should().Be(HistoricalAccessRefusal.PlanLimit);
        else
            entries.Should().BeEmpty("a rate limit passes by itself and is not a lost entitlement");
    }

    [Theory]
    [InlineData("daily bars", ProviderCapabilityKind.HistoricalBars)]
    [InlineData("5m intraday bars", ProviderCapabilityKind.HistoricalBars)]
    [InlineData("history", ProviderCapabilityKind.HistoricalBars)]
    [InlineData("quotes", ProviderCapabilityKind.HistoricalQuotes)]
    [InlineData("trades", ProviderCapabilityKind.HistoricalTrades)]
    [InlineData("availability", null)]
    [InlineData("dividends", null)]
    [InlineData("company profile", null)]
    public void OnlyRequestsForBarsQuotesAndTrades_AreAttributed(string request, ProviderCapabilityKind? expected)
        => ProviderHistoricalAccessLog.CapabilityOf(request).Should().Be(expected);

    [Fact]
    public void AnAdapterWithNoConnection_IsNotRecorded_AndALateEarlierResultDoesNotReplaceALaterOne()
    {
        var log = new ProviderHistoricalAccessLog();
        var label = Label("tiingo");
        var adapter = ProviderRuntimeProvenance.Attach(new object(), Context(label));
        var at = new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);

        log.Record(new object(), "history", null, at);
        log.Record(adapter, "history", HistoricalAccessRefusal.PlanLimit, at);
        log.Record(adapter, "history", HistoricalAccessRefusal.NotPermitted, at.AddMinutes(-1));
        log.Record(adapter, "history", null, at.AddMinutes(-2));

        log.ForConnection(label).Should().ContainSingle().Which.Should().Be(new HistoricalAccessObservation(
            ProviderCapabilityKind.HistoricalBars, "history", at.AddMinutes(-2), at, HistoricalAccessRefusal.PlanLimit));
    }

    private static string Label(string family) => ProviderProvenanceLabels.ConnectionId(family, "tenant-a", Guid.NewGuid().ToString("N"));

    private static ICredentialContext Context(string label)
    {
        var context = Substitute.For<ICredentialContext>();
        context.ProvenanceConnectionId.Returns(label);
        return context;
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
