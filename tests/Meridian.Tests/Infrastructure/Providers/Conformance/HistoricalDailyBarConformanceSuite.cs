using System.Net;
using System.Text;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Tests.Infrastructure.Providers.Conformance;

/// <summary>One synthetic session the scripted provider publishes. A null price or volume is absent on the wire.</summary>
public sealed record ConformanceSession(DateOnly Date, decimal? Open, decimal? High, decimal? Low, decimal? Close, long? Volume);

/// <summary>
/// Deterministic, network-free provider transport for conformance tests: every request is answered
/// by the current script (a response, a delay or an exception), and every request is recorded.
/// </summary>
public sealed class ScriptedProviderTransport : HttpMessageHandler
{
    private Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _script =
        (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

    /// <summary>Requests received, in order.</summary>
    public List<Uri> Requests { get; } = [];

    /// <summary>Answers every request with <paramref name="status"/> and <paramref name="body"/>.</summary>
    public void Respond(HttpStatusCode status, string body, string mediaType = "application/json")
        => _script = (_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) });

    /// <summary>Answers every request through <paramref name="script"/>.</summary>
    public void Script(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> script) => _script = script;

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (Requests)
            Requests.Add(request.RequestUri!);
        var response = await _script(request, cancellationToken).ConfigureAwait(false);
        response.RequestMessage ??= request;
        return response;
    }
}

/// <summary>
/// Capability conformance for daily historical bars. The suite is written against
/// <see cref="IHistoricalDataProvider"/> only: compiled adapters, declarative connector instances
/// and future out-of-process providers prove the same financial and operational guarantees by
/// supplying a factory and their wire format. Nothing here depends on a vendor name.
/// </summary>
/// <remarks>
/// Guarantees checked: bars are for the requested instrument and sessions, ordered and unique;
/// a declared price basis is honored on every bar; absent values never become bars (or zeros);
/// credential refusal, server errors, throttling and malformed payloads never produce bars;
/// caller cancellation propagates; a hung provider is bounded by the caller's cancellation.
/// </remarks>
public abstract class HistoricalDailyBarConformanceSuite
{
    /// <summary>Symbol every scenario requests.</summary>
    protected virtual string Symbol => "AAPL";

    /// <summary>Creates the provider under test over <paramref name="transport"/>, with retries disabled.</summary>
    protected abstract IHistoricalDataProvider CreateProvider(ScriptedProviderTransport transport);

    /// <summary>Renders sessions in the provider's wire format.</summary>
    protected abstract string Render(string symbol, IReadOnlyList<ConformanceSession> sessions);

    /// <summary>Media type of <see cref="Render"/>.</summary>
    protected virtual string MediaType => "application/json";

    /// <summary>A response body that is not the provider's format at all.</summary>
    protected virtual string MalformedBody => "<html><body>Service temporarily unavailable</body></html>";

    private static readonly DateOnly From = new(2026, 3, 2);
    private static readonly DateOnly To = new(2026, 3, 6);

    private static IReadOnlyList<ConformanceSession> GoodWeek =>
    [
        new(new(2026, 3, 2), 100.00m, 101.50m, 99.25m, 101.00m, 1_000_000),
        new(new(2026, 3, 3), 101.00m, 102.00m, 100.50m, 101.75m, 1_100_000),
        new(new(2026, 3, 4), 101.75m, 103.25m, 101.00m, 103.00m, 1_250_000),
        new(new(2026, 3, 5), 103.00m, 103.50m, 101.50m, 102.25m, 900_000),
        new(new(2026, 3, 6), 102.25m, 104.00m, 102.00m, 103.75m, 1_400_000)
    ];

    [Fact]
    public async Task ValidResponse_YieldsOrderedUniqueBarsForTheRequestedInstrumentAndSessions()
    {
        var transport = new ScriptedProviderTransport();
        transport.Respond(HttpStatusCode.OK, Render(Symbol, GoodWeek), MediaType);
        using var provider = CreateProvider(transport);

        var bars = await provider.GetDailyBarsAsync(Symbol, From, To);

        bars.Should().HaveCount(5);
        bars.Select(static b => b.SessionDate).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        bars.Should().OnlyContain(b => string.Equals(b.Symbol, Symbol, StringComparison.OrdinalIgnoreCase));
        bars.Should().OnlyContain(static b => b.SessionDate >= From && b.SessionDate <= To);
        bars.Should().OnlyContain(static b => !string.IsNullOrWhiteSpace(b.Source));
        bars[2].Close.Should().Be(103.00m, "prices are carried exactly, without rounding");
        bars[2].Volume.Should().Be(1_250_000);
        if (provider.DeclaredDailyPriceBasis != HistoricalPriceBasis.Unknown)
            bars.Should().OnlyContain(b => b.PriceBasis == provider.DeclaredDailyPriceBasis, "a declared basis is a promise about every bar");
        transport.Requests.Should().NotBeEmpty();
    }

    [Fact]
    public async Task AbsentPrice_IsNeverAdmittedAsAZeroOrFabricatedBar()
    {
        var sessions = GoodWeek.ToList();
        sessions[2] = sessions[2] with { Close = null };
        var transport = new ScriptedProviderTransport();
        transport.Respond(HttpStatusCode.OK, Render(Symbol, sessions), MediaType);
        using var provider = CreateProvider(transport);

        IReadOnlyList<HistoricalBar> bars;
        try
        {
            bars = await provider.GetDailyBarsAsync(Symbol, From, To);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return; // Refusing the whole response is conforming.
        }

        bars.Should().NotContain(static b => b.SessionDate == new DateOnly(2026, 3, 4), "a session without a close was not observed");
        bars.Should().OnlyContain(static b => b.Close > 0 && b.Open > 0 && b.High > 0 && b.Low > 0);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task FailedRequest_NeverReportsSuccessWithBars(HttpStatusCode status)
    {
        var transport = new ScriptedProviderTransport();
        transport.Respond(status, "{\"error\":\"synthetic\"}", "application/json");
        using var provider = CreateProvider(transport);

        IReadOnlyList<HistoricalBar>? bars = null;
        var failed = false;
        try
        {
            bars = await provider.GetDailyBarsAsync(Symbol, From, To);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failed = true;
        }

        (failed || bars is { Count: 0 }).Should().BeTrue($"HTTP {(int)status} carries no observations");
        if (status == HttpStatusCode.TooManyRequests)
            failed.Should().BeTrue("throttling must be visible so routing can wait or rotate, not read as an empty dataset");
    }

    [Fact]
    public async Task MalformedPayload_NeverYieldsBars()
    {
        var transport = new ScriptedProviderTransport();
        transport.Respond(HttpStatusCode.OK, MalformedBody, "text/html");
        using var provider = CreateProvider(transport);

        IReadOnlyList<HistoricalBar>? bars = null;
        try
        {
            bars = await provider.GetDailyBarsAsync(Symbol, From, To);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        (bars ?? []).Should().BeEmpty();
    }

    [Fact]
    public async Task CallerCancellation_Propagates()
    {
        var transport = new ScriptedProviderTransport();
        transport.Respond(HttpStatusCode.OK, Render(Symbol, GoodWeek), MediaType);
        using var provider = CreateProvider(transport);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => provider.GetDailyBarsAsync(Symbol, From, To, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task HungProvider_IsBoundedByCallerCancellation()
    {
        var transport = new ScriptedProviderTransport();
        transport.Script(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var provider = CreateProvider(transport);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var act = () => provider.GetDailyBarsAsync(Symbol, From, To, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
