using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Backtesting.Tests;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Workstation;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Meridian.Tests.Ui;

/// <summary>
/// Monitored discovery screens: a saved screen reruns once a day as of the previous day, records
/// why its shortlist changed, and a change awaits review in the operator inbox until someone marks
/// it reviewed. Also: freezing a population with a source cross-check kept on it. Every expected
/// membership is worked out from the synthetic closes the test writes.
/// </summary>
public sealed class StrategyBuilderDiscoveryMonitorEndpointsTests : IDisposable
{
    private const string Base = "/api/workstation/strategy/builder";
    private const string Inbox = "/api/workstation/operator/inbox";
    private const string Source = "synthetic-feed";
    private const string Tenant = "monitor-test-tenant";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), "meridian-tests", $"discovery-monitor-{Guid.NewGuid():N}");
    private readonly List<DateOnly> _sessions = Weekdays(new DateOnly(2016, 1, 4), 70);
    private readonly FakeTimeProvider _clock = new();

    public StrategyBuilderDiscoveryMonitorEndpointsTests() => Directory.CreateDirectory(_dataRoot);

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    private static double Rise(int i) => 20d + 0.1 * i;

    private static FakeSecurityMaster UsdMaster(params string[] tickers)
    {
        var master = new FakeSecurityMaster();
        foreach (var ticker in tickers)
            master.Add(ticker, issuer: $"{ticker} Holdings");
        return master;
    }

    /// <summary>Shortlists what has not lost money over 20 sessions and moves less than 50% a year.</summary>
    private static StrategyBuilderDiscoveryRequest TrendScreen(string? barSource = null) =>
        new(
            Symbols: ["RISE", "FALL", "FLAT"],
            BarSource: barSource,
            Criteria:
            [
                new(StrategyBuilderDiscoveryMetric.TotalReturn, StrategyBuilderDiscoveryComparison.AtLeast, 0d, Window: 20),
                new(StrategyBuilderDiscoveryMetric.AnnualizedVolatility, StrategyBuilderDiscoveryComparison.AtMost, 0.5, Window: 20)
            ],
            Ranking: [new(StrategyBuilderDiscoveryMetric.TotalReturn, Window: 20)]);

    /// <summary>Morning (UTC) of the day after <paramref name="session"/>, so the monitor screens as of that session.</summary>
    private void SetClockToDayAfter(DateOnly session) =>
        _clock.SetUtcNow(new DateTimeOffset(session.AddDays(1).ToDateTime(new TimeOnly(6, 0)), TimeSpan.Zero));

    // ------------------------------------------------------------------ //
    //  Monitoring                                                          //
    // ------------------------------------------------------------------ //

    [Fact]
    public async Task MonitoredScreen_RerunsDaily_ExplainsAChangedProviderObservation_AndAwaitsReviewInTheInbox()
    {
        await WriteAsync("RISE", Rise);
        await WriteAsync("FALL", i => 30d - 0.1 * i);
        await WriteAsync("FLAT", _ => 25d);
        var master = UsdMaster("RISE", "FALL", "FLAT");
        var asOf = _sessions[40];
        SetClockToDayAfter(asOf);

        await using var manager = await CreateAppAsync(UserPermission.ManageStrategies | UserPermission.ViewStrategies, master);
        var client = manager.GetTestClient();
        var saved = await SaveAsync(client, "Steady uptrends", TrendScreen());

        // Monitoring is a change to the screen: a viewer may not turn it on.
        await using (var viewer = await CreateAppAsync(UserPermission.ViewStrategies, master))
        {
            (await viewer.GetTestClient().PostAsJsonAsync($"{Base}/discovery/saved-screens/{saved.ScreenId}/monitor", new StrategyBuilderDiscoveryMonitorRequest(true), Json))
                .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        var monitored = await PostAsync<StrategyBuilderDiscoverySavedScreen>(client, $"{Base}/discovery/saved-screens/{saved.ScreenId}/monitor", new StrategyBuilderDiscoveryMonitorRequest(true));
        monitored.Monitor.Should().NotBeNull();
        monitored.Monitor!.TenantId.Should().Be(Tenant);

        // 1. First scheduled pass: as of the session before the clock's day. RISE climbs and FLAT
        //    never moves (return 0, no volatility), so both qualify; FALL loses money.
        var monitor = manager.Services.GetRequiredService<StrategyBuilderDiscoveryMonitorService>();
        var first = await monitor.RunDueAsync();
        first.Should().BeEquivalentTo(new StrategyBuilderDiscoveryMonitorPass(asOf, 1, 1, 0, 0));
        var afterFirst = await GetScreenAsync(client, saved.ScreenId);
        afterFirst.History.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            AsOf = asOf,
            Trigger = StrategyBuilderDiscoveryRunTrigger.Scheduled,
            Shortlisted = 2,
            Complete = true,
            FirstRun = true
        });
        (await DiscoveryItemsAsync(client)).Should().BeEmpty("a first run has nothing to compare with, so nothing to review");

        // The same day, nothing is due again.
        (await monitor.RunDueAsync()).Should().BeEquivalentTo(new StrategyBuilderDiscoveryMonitorPass(asOf, 1, 0, 0, 1));

        // 2. The provider revises FLAT: from session 30 it closes at 24, so over the 20 sessions to
        //    session 41 it has lost 4% and leaves. Nothing else changes.
        await WriteAsync("FLAT", i => i >= 30 ? 24d : 25d, first: 0, sequenceBase: 1_000_000, file: "revision");
        var nextAsOf = _sessions[41];
        SetClockToDayAfter(nextAsOf);

        // After a restart: a fresh store and monitor read the same files.
        var restartedStore = new StrategyBuilderDiscoveryStore(_dataRoot, _clock);
        var restarted = new StrategyBuilderDiscoveryMonitorService(
            manager.Services.GetRequiredService<StrategyBuilderDiscoveryService>(), restartedStore, _clock);
        (await restarted.RunDueAsync()).Should().BeEquivalentTo(new StrategyBuilderDiscoveryMonitorPass(nextAsOf, 1, 1, 0, 0));

        var afterSecond = await GetScreenAsync(client, saved.ScreenId);
        var change = afterSecond.History![0];
        change.AsOf.Should().Be(nextAsOf);
        change.FirstRun.Should().BeFalse();
        change.Entered.Should().BeEmpty();
        change.Left.Should().ContainSingle().Which.Symbol.Should().Be("FLAT");
        change.Left[0].Explanation.Should().ContainSingle()
            .Which.Should().Contain("met at 0").And.Contain("not met at -0.04");

        // 3. The change waits in the operator inbox for a strategy viewer of this tenant only.
        await using (var viewer = await CreateAppAsync(UserPermission.ViewStrategies, master))
        {
            var items = await DiscoveryItemsAsync(viewer.GetTestClient());
            items.Should().ContainSingle();
            items[0].Label.Should().Be("Discovery shortlist changed: Steady uptrends");
            items[0].Detail.Should().Contain("left: FLAT").And.Contain($"as of {nextAsOf:yyyy-MM-dd}").And.Contain("not an instruction to trade");
            items[0].Tone.Should().Be(OperatorWorkItemToneDto.Warning);
            items[0].AuditReference.Should().Be(saved.ScreenId);

            (await viewer.GetTestClient().PostAsJsonAsync($"{Base}/discovery/saved-screens/{saved.ScreenId}/review", new StrategyBuilderDiscoveryReviewRequest(), Json))
                .StatusCode.Should().Be(HttpStatusCode.Forbidden, "marking runs reviewed changes the screen");
        }

        await using (var other = await CreateAppAsync(UserPermission.ViewStrategies, master, tenant: "other-tenant"))
        {
            (await DiscoveryItemsAsync(other.GetTestClient())).Should().BeEmpty();
        }

        // 4. Marking the runs reviewed clears the item; the history stays.
        var reviewed = await PostAsync<StrategyBuilderDiscoverySavedScreen>(client, $"{Base}/discovery/saved-screens/{saved.ScreenId}/review",
            new StrategyBuilderDiscoveryReviewRequest(change.RanAt));
        reviewed.ReviewedThrough.Should().Be(change.RanAt);
        reviewed.ReviewedBy.Should().Be("research-analyst");
        reviewed.History.Should().HaveCount(2);
        (await DiscoveryItemsAsync(client)).Should().BeEmpty();

        // 5. Turning monitoring off stops scheduled runs.
        await PostAsync<StrategyBuilderDiscoverySavedScreen>(client, $"{Base}/discovery/saved-screens/{saved.ScreenId}/monitor", new StrategyBuilderDiscoveryMonitorRequest(false));
        SetClockToDayAfter(_sessions[42]);
        (await monitor.RunDueAsync()).Monitored.Should().Be(0);
    }

    [Fact]
    public async Task MonitoredScreen_ThatCannotRun_IsRecordedAsFailed_AttemptedOnceADay_AndAwaitsReview()
    {
        // Every stored symbol, but nothing is stored: the screen has nothing to screen.
        var master = UsdMaster();
        SetClockToDayAfter(_sessions[40]);
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies, master);
        var client = app.GetTestClient();
        var saved = await SaveAsync(client, "Everything stored", TrendScreen() with { Symbols = null, AllStoredSymbols = true });
        await PostAsync<StrategyBuilderDiscoverySavedScreen>(client, $"{Base}/discovery/saved-screens/{saved.ScreenId}/monitor", new StrategyBuilderDiscoveryMonitorRequest(true));
        var monitor = app.Services.GetRequiredService<StrategyBuilderDiscoveryMonitorService>();

        (await monitor.RunDueAsync()).Failed.Should().Be(1);
        (await monitor.RunDueAsync()).NotDue.Should().Be(1, "a failed screen is not retried until the next day");

        var screen = await GetScreenAsync(client, saved.ScreenId);
        screen.LastRun.Should().BeNull("a failed run records no shortlist");
        var failure = screen.History.Should().ContainSingle().Subject;
        failure.Complete.Should().BeFalse();
        failure.Error.Should().Contain("Nothing to screen");

        var items = await DiscoveryItemsAsync(client);
        items.Should().ContainSingle().Which.Label.Should().Be("Discovery screen needs attention: Everything stored");
        items[0].Detail.Should().Contain("one run failed");
        (await DiscoveryItemsAsync(client)).Single().WorkItemId.Should().Be(items[0].WorkItemId);

        SetClockToDayAfter(_sessions[41]);
        (await monitor.RunDueAsync()).Failed.Should().Be(1);
        var next = (await DiscoveryItemsAsync(client)).Single();
        next.WorkItemId.Should().NotBe(items[0].WorkItemId, "dismissing the previous run must not hide this one");
        next.AuditReference.Should().Be(saved.ScreenId);
    }

    [Fact]
    public async Task MonitorPass_AliasesAreDistinct_AndInvalidPriorMembershipDoesNotBlockLaterScreens()
    {
        await WriteAsync("RISE", Rise);
        await WriteAsync("OTHER", Rise);
        var master = UsdMaster("RISE");
        master.AddTickerAlias("RISE", "OTHER");
        SetClockToDayAfter(_sessions[40]);
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies, master);
        var client = app.GetTestClient();
        foreach (var name in new[] { "First", "Second" })
        {
            var saved = await SaveAsync(client, name, TrendScreen() with { Symbols = ["RISE", "OTHER"] });
            await PostAsync<StrategyBuilderDiscoverySavedScreen>(client, $"{Base}/discovery/saved-screens/{saved.ScreenId}/monitor",
                new StrategyBuilderDiscoveryMonitorRequest(true));
        }

        var monitor = app.Services.GetRequiredService<StrategyBuilderDiscoveryMonitorService>();
        (await monitor.RunDueAsync()).Ran.Should().Be(2);
        var store = app.Services.GetRequiredService<StrategyBuilderDiscoveryStore>();
        var first = (await store.ListMonitoredScreensAsync())[0];
        var run = first.LastRun!;
        run.Members.Select(m => m.Symbol).Should().BeEquivalentTo("RISE", "OTHER");
        run.Members.Select(m => m.IdentityKey).Distinct().Should().ContainSingle();

        // A duplicate of the same ticker and identity is corrupt, unlike two valid ticker aliases.
        var invalid = first with { LastRun = run with { Members = [run.Members[0], run.Members[0]] } };
        var path = Directory.GetFiles(_dataRoot, $"{first.ScreenId}.json", SearchOption.AllDirectories).Single();
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(invalid, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoverySavedScreen));
        SetClockToDayAfter(_sessions[41]);
        var pass = await monitor.RunDueAsync();
        pass.Failed.Should().Be(1);
        pass.Ran.Should().Be(1);
        (await GetScreenAsync(client, first.ScreenId)).History![0].Error.Should().NotBeNull();
        (await monitor.RunDueAsync()).NotDue.Should().Be(2);
    }

    [Fact]
    public async Task MonitorPass_WhenCancelled_RecordsNothing()
    {
        await WriteAsync("RISE", Rise);
        SetClockToDayAfter(_sessions[40]);
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies, UsdMaster("RISE"));
        var client = app.GetTestClient();
        var saved = await SaveAsync(client, "Cancelled", TrendScreen() with { Symbols = ["RISE"] });
        await PostAsync<StrategyBuilderDiscoverySavedScreen>(client, $"{Base}/discovery/saved-screens/{saved.ScreenId}/monitor", new StrategyBuilderDiscoveryMonitorRequest(true));

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var act = () => app.Services.GetRequiredService<StrategyBuilderDiscoveryMonitorService>().RunDueAsync(cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await GetScreenAsync(client, saved.ScreenId)).History.Should().BeNullOrEmpty();
    }

    // ------------------------------------------------------------------ //
    //  Populations frozen with a source cross-check                        //
    // ------------------------------------------------------------------ //

    [Fact]
    public void Freeze_TickerAliasesKeepTheirOwnSourceAssessments()
    {
        var row = new StrategyBuilderDiscoveryRow("FIRST", "shared", default, default, true, [], [], [],
            new(1, 1, []), new(null, null, 0, null, [], [], 0, []));
        var screened = new StrategyBuilderDiscoveryResponse(default, default, null, default, "hash",
            [row, row with { Symbol = "SECOND" }]);
        var check = new StrategyBuilderDiscoveryStabilityResponse(default, "hash", ["a", "b"],
            [new("SECOND", "shared", StrategyBuilderDiscoveryStability.NotCovered, [], ["missing"]),
             new("FIRST", "shared", StrategyBuilderDiscoveryStability.ShortlistedUnderEverySource, [], [])]);

        var members = StrategyBuilderDiscoverySourceStability.ForPopulation(check, screened).Members;

        members.Select(m => (m.Symbol, m.Stability)).Should().Equal(
            ("FIRST", StrategyBuilderDiscoveryStability.ShortlistedUnderEverySource),
            ("SECOND", StrategyBuilderDiscoveryStability.NotCovered));
    }

    [Fact]
    public async Task Freeze_WithSourceCrossCheck_KeepsEachMembersStanding_AndBindsItToTheContentHash()
    {
        // Both sources agree on RISE. On FLAT they disagree: feed-a never moves, feed-b closes at
        // 24 from session 30 and so has lost 4% over the window.
        await WriteAsync("RISE", Rise, source: "feed-a");
        await WriteAsync("RISE", Rise, source: "feed-b");
        await WriteAsync("FALL", i => 30d - 0.1 * i, source: "feed-a");
        await WriteAsync("FLAT", _ => 25d, source: "feed-a");
        await WriteAsync("FLAT", i => i >= 30 ? 24d : 25d, source: "feed-b");
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies, UsdMaster("RISE", "FALL", "FLAT"));
        var client = app.GetTestClient();
        var screen = TrendScreen(barSource: "feed-a") with { AsOf = _sessions[41] };

        var plain = await PostAsync<StrategyBuilderResearchPopulation>(client, $"{Base}/discovery/populations",
            new StrategyBuilderPopulationCreateRequest("Plain", screen));
        var checkedPopulation = await PostAsync<StrategyBuilderResearchPopulation>(client, $"{Base}/discovery/populations",
            new StrategyBuilderPopulationCreateRequest("Cross-checked", screen, CrossCheckSources: true));

        plain.SourceCheck.Should().BeNull();
        checkedPopulation.Members.Select(m => m.Symbol).Should().Equal(plain.Members.Select(m => m.Symbol));
        checkedPopulation.Members.Select(m => m.Symbol).Should().Equal("RISE", "FLAT");
        checkedPopulation.ContentHash.Should().NotBe(plain.ContentHash, "the recorded check is part of what the hash vouches for");

        var check = checkedPopulation.SourceCheck!;
        check.AsOf.Should().Be(_sessions[41]);
        check.Sources.Should().BeEquivalentTo("feed-a", "feed-b");
        check.Members.Select(m => (m.Symbol, m.Stability)).Should().Equal(
            ("RISE", StrategyBuilderDiscoveryStability.ShortlistedUnderEverySource),
            ("FLAT", StrategyBuilderDiscoveryStability.DependsOnSource));
        check.Members[1].Differences.Should().NotBeEmpty();

        var reread = await client.GetFromJsonAsync<StrategyBuilderResearchPopulation>($"{Base}/discovery/populations/{checkedPopulation.PopulationId}", Json);
        reread!.SourceCheck.Should().BeEquivalentTo(check);
        reread.ContentHash.Should().Be(checkedPopulation.ContentHash);

        // A modified cross-check must fail both the detail and list integrity checks.
        var path = Directory.EnumerateFiles(_dataRoot, $"{checkedPopulation.PopulationId}.json", SearchOption.AllDirectories).Single();
        var altered = checkedPopulation with { SourceCheck = check with { Warnings = ["changed after freezing"] } };
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(altered, StrategyBuilderJsonContext.Default.StrategyBuilderResearchPopulation));
        (await client.GetAsync($"{Base}/discovery/populations/{checkedPopulation.PopulationId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var intact = await client.GetFromJsonAsync<List<StrategyBuilderResearchPopulation>>($"{Base}/discovery/populations", Json);
        intact!.Should().ContainSingle().Which.PopulationId.Should().Be(plain.PopulationId);
    }

    [Fact]
    public async Task Freeze_WithSourceCrossCheck_IsRefusedWhenThereIsNothingToCrossCheck()
    {
        await WriteAsync("RISE", Rise);
        await WriteAsync("FLAT", _ => 25d);
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies, UsdMaster("RISE", "FLAT"));

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/discovery/populations",
            new StrategyBuilderPopulationCreateRequest("One source", TrendScreen() with { Symbols = ["RISE", "FLAT"], AsOf = _sessions[41] }, CrossCheckSources: true), Json);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("not frozen");
        (await app.GetTestClient().GetFromJsonAsync<List<StrategyBuilderResearchPopulation>>($"{Base}/discovery/populations", Json)).Should().BeEmpty();
    }

    // ------------------------------------------------------------------ //
    //  Helpers                                                             //
    // ------------------------------------------------------------------ //

    private static async Task<T> PostAsync<T>(HttpClient client, string path, object body)
    {
        var response = await client.PostAsJsonAsync(path, body, Json);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }

    private static Task<StrategyBuilderDiscoverySavedScreen> SaveAsync(HttpClient client, string name, StrategyBuilderDiscoveryRequest screen) =>
        PostAsync<StrategyBuilderDiscoverySavedScreen>(client, $"{Base}/discovery/saved-screens", new StrategyBuilderDiscoverySaveRequest(name, screen));

    private static async Task<StrategyBuilderDiscoverySavedScreen> GetScreenAsync(HttpClient client, string screenId)
    {
        var screens = await client.GetFromJsonAsync<List<StrategyBuilderDiscoverySavedScreen>>($"{Base}/discovery/saved-screens", Json);
        return screens!.Single(s => s.ScreenId == screenId);
    }

    private static async Task<IReadOnlyList<OperatorWorkItemDto>> DiscoveryItemsAsync(HttpClient client)
    {
        var response = await client.GetAsync(Inbox);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var inbox = await response.Content.ReadFromJsonAsync<OperatorInboxDto>(Json);
        return [.. inbox!.Items.Where(item => item.Kind == OperatorWorkItemKindDto.DiscoveryMembershipChange)];
    }

    /// <summary>Stores daily bars the way providers and imports do: market events under the symbol's folder.</summary>
    private async Task WriteAsync(
        string symbol, Func<int, double> close, int first = 0, string source = Source, long sequenceBase = 0, string file = "bars")
    {
        var lines = new List<string>();
        for (var i = first; i < _sessions.Count; i++)
        {
            var price = Math.Round((decimal)close(i), 4);
            var bar = new HistoricalBar(symbol, _sessions[i], price, price, price, price, 5_000, source, sequenceBase + i + 1, PriceBasis: HistoricalPriceBasis.Raw);
            lines.Add(JsonSerializer.Serialize(
                MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, source, bar.SequenceNumber),
                MarketDataJsonContext.HighPerformanceOptions));
        }

        var directory = Path.Combine(_dataRoot, symbol, "HistoricalBar");
        Directory.CreateDirectory(directory);
        await File.AppendAllLinesAsync(Path.Combine(directory, $"{file}_{source}.jsonl"), lines);
    }

    private async Task<WebApplication> CreateAppAsync(UserPermission permissions, FakeSecurityMaster securityMaster, string tenant = Tenant)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        var discovery = new StrategyBuilderDiscoveryService(_dataRoot, new StrategyBuilderReferenceService(securityMaster), _clock);
        var store = new StrategyBuilderDiscoveryStore(_dataRoot, _clock);
        builder.Services.AddSingleton(discovery);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(new StrategyBuilderDiscoveryMonitorService(discovery, store, _clock));

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "research-analyst";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "monitor-test-company";
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = tenant;
            await next();
        });
        app.MapWorkstationEndpoints(Json);
        await app.StartAsync();
        return app;
    }

    private static List<DateOnly> Weekdays(DateOnly start, int count)
    {
        var days = new List<DateOnly>(count);
        for (var date = start; days.Count < count; date = date.AddDays(1))
        {
            if (date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                days.Add(date);
        }

        return days;
    }
}
