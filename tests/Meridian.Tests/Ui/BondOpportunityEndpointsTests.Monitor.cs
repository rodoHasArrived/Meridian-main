using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Instruments.FixedIncome;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class BondOpportunityEndpointsTests
{
    private const string Inbox = "/api/workstation/operator/inbox";

    [Fact]
    public async Task MonitoredStudy_RechecksEachWeekday_ReportsAChangeOnce_AndRemembersABondItCouldNotJudge()
    {
        var steady = AddBond("STEADY 5 28", "Alpha");
        var leaver = AddBond("LEAVER 5 28", "Beta");
        var silent = AddBond("SILENT 5 28", "Gamma");
        await using var app = await AppAsync();
        var client = app.GetTestClient();
        var monitor = app.Services.GetRequiredService<BondOpportunityMonitorService>();
        foreach (var bond in new[] { steady, leaver, silent })
            await QuoteAsync(app, bond, 98m);
        var study = await SaveStudyAsync(client, Request() with { Criteria = [new(BondOpportunityMetric.YieldToWorst, Minimum: 0.05m)] });
        (await SetMonitorAsync(client, study.StudyId, true)).Enabled.Should().BeTrue();

        // Friday 2 January: yesterday is the study's own date, so there is nothing new to judge.
        _clock.Now = Noon.AddDays(1);
        (await monitor.RunDueAsync()).Should().Be(new BondOpportunityMonitorPass(AsOf, 1, 0, 0, 1));

        // Saturday judges Friday. One price has risen, and one bond has no quote for the new settlement.
        var friday = new DateOnly(2026, 1, 2);
        await QuoteAsync(app, steady, 98m, date: friday, settlement: friday);
        await QuoteAsync(app, leaver, 102m, date: friday, settlement: friday);
        _clock.Now = Noon.AddDays(2);
        (await monitor.RunDueAsync()).Should().Be(new BondOpportunityMonitorPass(friday, 1, 1, 0, 0));
        (await monitor.RunDueAsync()).NotDue.Should().Be(1, "a study is tried once a day");
        var first = (await GetMonitorAsync(client, study.StudyId)).Runs.Single();
        first.Left.Single().SecurityId.Should().Be(leaver);
        first.Left.Single().Reasons.Single().Should().Contain("met at 6.0").And.Contain("not met at");
        first.Unresolved.Single().SecurityId.Should().Be(silent);

        var item = (await InboxAsync(client)).Single();
        item.Label.Should().Be("Bond study changed: Study");
        item.Detail.Should().Contain("no longer qualify: LEAVER 5 28").And.Contain("can no longer be judged: SILENT 5 28").And.Contain("not an instruction to trade");
        (item.Workspace, item.TargetPageTag, item.AuditReference).Should().Be(("Accounting", "BondOpportunities", study.StudyId.ToString("D")));

        // Reviewing clears it. Sunday and Monday still point at Friday, so neither runs.
        (await PostAsync<BondOpportunityMonitor>(client, $"{Studies}/{study.StudyId}/monitor/review", new BondOpportunityMonitorReviewRequest(first.RanAtUtc)))
            .ReviewedBy.Should().Be("operator");
        (await InboxAsync(client)).Should().BeEmpty();
        foreach (var day in new[] { 3, 4 })
        {
            _clock.Now = Noon.AddDays(day);
            (await monitor.RunDueAsync()).Ran.Should().Be(0);
        }

        // Tuesday judges Monday: the departure and the silent bond are old news.
        var monday = new DateOnly(2026, 1, 5);
        await QuoteAsync(app, steady, 98m, date: monday, settlement: monday);
        await QuoteAsync(app, leaver, 102m, date: monday, settlement: monday);
        _clock.Now = Noon.AddDays(5);
        (await monitor.RunDueAsync()).Ran.Should().Be(1);
        var second = (await GetMonitorAsync(client, study.StudyId)).Runs[0];
        (second.Left.Count, second.Unresolved.Single().SecurityId, second.NeedsReview).Should().Be((0, silent, false));
        (await InboxAsync(client)).Should().BeEmpty();

        // Wednesday: the silent bond is quoted again, too high. Its exit is still reported against when it last qualified.
        var tuesday = new DateOnly(2026, 1, 6);
        foreach (var (bond, price) in new[] { (steady, 98m), (leaver, 102m), (silent, 103m) })
            await QuoteAsync(app, bond, price, date: tuesday, settlement: tuesday);
        _clock.Now = Noon.AddDays(6);
        await monitor.RunDueAsync();
        (await GetMonitorAsync(client, study.StudyId)).Runs[0].Left.Single().SecurityId.Should().Be(silent);
        var listed = (await client.GetFromJsonAsync<BondOpportunityStudyList>(Studies, Transport))!.Studies.Single();
        (listed.Monitored, listed.RunsAwaitingReview).Should().Be((true, 1));

        // The study is what was saved, whatever the schedule found; turning it off keeps the history.
        (await client.GetFromJsonAsync<BondOpportunityStudy>($"{Studies}/{study.StudyId}", Transport))!.Result.ContentSha256.Should().Be(study.Result.ContentSha256);
        var stopped = await SetMonitorAsync(client, study.StudyId, false);
        (stopped.Enabled, stopped.Runs.Count).Should().Be((false, 3));
        _clock.Now = Noon.AddDays(7);
        (await monitor.RunDueAsync()).Monitored.Should().Be(0);
    }

    [Fact]
    public async Task MonitoredStudy_ThatCannotRun_SaysWhyOnceADay_AndDoesNotStopTheOthers()
    {
        AddBond("ONE 5 28", "Alpha");
        await using var app = await AppAsync();
        var client = app.GetTestClient();
        var monitor = app.Services.GetRequiredService<BondOpportunityMonitorService>();
        var narrow = await SaveStudyAsync(client, Request() with { Terms = Terms(_clock.Now) with { Issuer = "alpha" } });
        var wide = await SaveStudyAsync(client, Request());
        await SetMonitorAsync(client, narrow.StudyId, true);
        await SetMonitorAsync(client, wide.StudyId, true);
        for (var index = 0; index < BondOpportunityService.MaximumBonds; index++)
            AddBond($"MANY {index}", "Beta");

        _clock.Now = Noon.AddDays(2);
        var pass = await monitor.RunDueAsync();

        (pass.Ran, pass.Failed).Should().Be((1, 1));
        (await monitor.RunDueAsync()).NotDue.Should().Be(2);
        (await GetMonitorAsync(client, wide.StudyId)).Runs.Single().Error.Should().Contain("More than 100 bonds match");
        (await InboxAsync(client)).Single().Detail.Should().Contain("a recheck failed").And.Contain("More than 100 bonds match");
    }

    [Fact]
    public async Task MonitoredStudy_WithADamagedSchedule_IsReportedInsteadOfStoppingSilently()
    {
        AddBond("ONE 5 28", "Alpha");
        await using var app = await AppAsync();
        var client = app.GetTestClient();
        var study = await SaveStudyAsync(client, Request());
        await SetMonitorAsync(client, study.StudyId, true);
        var path = Directory.EnumerateFiles(Path.Combine(_root, "bonds", "opportunity-monitors"), "*.json", SearchOption.AllDirectories).Single();
        // A schedule that names another tenant must never run: it would read that tenant's quotes.
        await File.WriteAllTextAsync(path, (await File.ReadAllTextAsync(path)).Replace("\"tenant\"", "\"other-tenant\"", StringComparison.Ordinal));

        _clock.Now = Noon.AddDays(2);
        var pass = await app.Services.GetRequiredService<BondOpportunityMonitorService>().RunDueAsync();

        (pass.Ran, pass.Failed).Should().Be((0, 1));
        (await InboxAsync(client)).Single().Label.Should().Be("Bond study schedules could not be read");
        (await client.GetFromJsonAsync<BondOpportunityStudyList>(Studies, Transport))!.UnreadableStudies.Should().Be(1);
    }

    [Fact]
    public async Task MonitoredStudy_CancelledPartWay_RecordsNothing()
    {
        var bond = AddBond("ONE 5 28", "Alpha");
        await using var app = await AppAsync();
        var client = app.GetTestClient();
        await QuoteAsync(app, bond, 98m);
        var study = await SaveStudyAsync(client, Request());
        await SetMonitorAsync(client, study.StudyId, true);
        using var cancellation = new CancellationTokenSource();
        var screens = Substitute.For<IBondOpportunityService>();
        screens.RecheckAsync(default!, default!, default!, default).ReturnsForAnyArgs(async call =>
        {
            await cancellation.CancelAsync();
            return new BondOpportunityRecheck(BondOpportunityService.Summarize(study), study.Result, [], [], []);
        });
        _clock.Now = Noon.AddDays(2);
        var service = new BondOpportunityMonitorService(screens, app.Services.GetRequiredService<IBondOpportunityStudyStore>(),
            app.Services.GetRequiredService<IBondOpportunityMonitorStore>(), _clock);

        var act = () => service.RunDueAsync(cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await GetMonitorAsync(client, study.StudyId)).Runs.Should().BeEmpty();
    }

    [Fact]
    public async Task Monitor_IsScopedToItsCompany_AndChangingItNeedsAResearchPermission()
    {
        AddBond("ONE 5 28", "Alpha");
        await using var owner = await AppAsync();
        var study = await SaveStudyAsync(owner.GetTestClient(), Request());
        await SetMonitorAsync(owner.GetTestClient(), study.StudyId, true);
        var route = $"{Studies}/{study.StudyId}/monitor";

        await using var viewer = await AppAsync(permissions: UserPermission.ViewSecurityMaster);
        (await viewer.GetTestClient().PostAsJsonAsync(route, new BondOpportunityMonitorRequest(false), Transport)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.GetTestClient().PostAsJsonAsync(route + "/review", new BondOpportunityMonitorReviewRequest(_clock.Now), Transport)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.GetTestClient().GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.OK);

        await using var other = await AppAsync(company: "other-company");
        (await other.GetTestClient().GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await other.GetTestClient().PostAsJsonAsync(route, new BondOpportunityMonitorRequest(true), Transport)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task HostedClock_RunsDueStudiesAfterStartup_AndKeepsGoingAfterAFailedPass()
    {
        var clock = new FakeTimeProvider(Noon);
        var passes = new SemaphoreSlim(0);
        var monitors = Substitute.For<IBondOpportunityMonitorStore>();
        monitors.ListEnabledAsync(Arg.Any<CancellationToken>()).Returns<BondOpportunityMonitorList>(_ =>
        {
            passes.Release();
            throw new IOException("synthetic outage");
        });
        var services = new ServiceCollection().AddSingleton(new BondOpportunityMonitorService(
            Substitute.For<IBondOpportunityService>(), Substitute.For<IBondOpportunityStudyStore>(), monitors, clock)).BuildServiceProvider();
        using var hosted = new BondOpportunityMonitorHostedService(services, clock, NullLogger<BondOpportunityMonitorHostedService>.Instance);
        await hosted.StartAsync(default);
        (await passes.WaitAsync(TimeSpan.Zero)).Should().BeFalse("nothing runs while the host is still starting");

        // The timer may be created just after a step, so step until each pass is seen.
        for (var pass = 0; pass < 2; pass++)
        {
            var seen = false;
            for (var step = 0; step < 100 && !seen; step++)
            {
                clock.Advance(pass == 0 ? BondOpportunityMonitorHostedService.StartupDelay : BondOpportunityMonitorHostedService.PollInterval);
                seen = await passes.WaitAsync(TimeSpan.FromMilliseconds(100));
            }
            seen.Should().BeTrue();
        }
        await hosted.StopAsync(default);
    }

    [Theory]
    [InlineData("2026-01-08", "2026-01-09", "2026-01-09", "2026-01-12")] // Thursday T+1, run for Friday
    [InlineData("2026-01-08", "2026-01-12", "2026-01-12", "2026-01-14")] // Thursday T+2 over a weekend
    [InlineData("2026-01-08", "2026-01-08", "2026-01-09", "2026-01-09")]
    public void ScheduledSettlement_KeepsTheStudysLagInWeekdays(string studied, string settled, string asOf, string expected)
    {
        var request = Request() with { Terms = Terms(_clock.Now) with { AsOf = DateOnly.Parse(studied) }, SettlementDate = DateOnly.Parse(settled) };
        BondOpportunityMonitorService.SettlementFor(request, DateOnly.Parse(asOf)).Should().Be(DateOnly.Parse(expected));
    }

    [Fact]
    public async Task RegisteredQuoteSource_OutsideARequest_ReadsOnlyAsTheTenantAJobDeclares()
    {
        var market = Substitute.For<IBondMarketDataService>();
        var request = Substitute.For<IWorkstationTenantContextAccessor>();
        request.GetRequired().Returns(_ => throw new InvalidOperationException("A tenant-scoped workstation request context is required."));
        var services = new ServiceCollection();
        services.AddSingleton(market);
        services.AddSingleton(request);
        services.AddBondWorkflowServices();
        await using var provider = services.BuildServiceProvider();
        var quotes = provider.GetRequiredService<IBondWorkflowQuoteSource>();
        var id = Guid.NewGuid();

        var undeclared = () => quotes.GetAsync(id);
        await undeclared.Should().ThrowAsync<InvalidOperationException>();
        using (FundScopeTenantAuthority.Enter("tenant-b", "test"))
            await quotes.GetAsync(id);

        await market.Received(1).GetAsync("tenant-b", id, Arg.Any<CancellationToken>());
        await market.ReceivedWithAnyArgs(1).GetAsync(default!, default, default);
    }

    private async Task<BondOpportunityStudy> SaveStudyAsync(HttpClient client, BondOpportunityRequest request)
    {
        var reviewed = await PostAsync<BondOpportunityResult>(client, Screen, request);
        return await PostAsync<BondOpportunityStudy>(client, Studies, new BondOpportunityStudySaveRequest("Study", request, reviewed.ContentSha256));
    }

    private static Task<BondOpportunityMonitor> SetMonitorAsync(HttpClient client, Guid study, bool enabled)
        => PostAsync<BondOpportunityMonitor>(client, $"{Studies}/{study}/monitor", new BondOpportunityMonitorRequest(enabled));

    private static async Task<BondOpportunityMonitor> GetMonitorAsync(HttpClient client, Guid study)
        => (await client.GetFromJsonAsync<BondOpportunityMonitor>($"{Studies}/{study}/monitor", Transport))!;

    private static async Task<OperatorWorkItemDto[]> InboxAsync(HttpClient client)
        => [.. (await client.GetFromJsonAsync<OperatorInboxDto>(Inbox, Transport))!.Items.Where(item => item.WorkItemId.Contains("bond-study", StringComparison.Ordinal))];

    private static async Task<T> PostAsync<T>(HttpClient client, string route, object body)
    {
        using var response = await client.PostAsJsonAsync(route, body, Transport);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>(Transport))!;
    }
}
