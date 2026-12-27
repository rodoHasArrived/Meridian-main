using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Storage;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// The exercise-notice workflow over HTTP with the real store, verifier and calculation: one operator
/// records what the source document says, another finds it in the inbox and decides it, and only then can
/// a cash-flow scenario carry the exercise as noticed rather than hypothetical.
/// </summary>
public sealed class ExerciseNoticeWorkflowEndpointTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Guid SecurityId = Guid.Parse("a5216409-4871-4df4-90e2-5188d155c329");
    private static readonly DateTimeOffset At = new(2026, 6, 2, 9, 0, 0, TimeSpan.Zero);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("meridian-exercise-notice-");
    private string _actor = "recorder";
    private UserPermission _permissions = UserPermission.ModifySecurityMaster;

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public async Task ANoticeIsRecorded_DecidedByAnotherOperator_AndThenCarriesAScenarioExercise()
    {
        await using var app = await CreateAppAsync();
        using var client = app.GetTestClient();
        var noticeId = Guid.NewGuid();

        var recorded = await client.PostAsJsonAsync(Notices, Notice(noticeId), Json);
        recorded.StatusCode.Should().Be(HttpStatusCode.OK, await recorded.Content.ReadAsStringAsync());
        (await recorded.Content.ReadFromJsonAsync<BondExerciseNoticeDto>(Json))!.RecordedBy.Should().Be("recorder");

        // The recorder is told who acts next, and cannot decide their own notice.
        var own = (await NoticeItemsAsync(client)).Should().ContainSingle().Subject;
        own.Tone.Should().Be(OperatorWorkItemToneDto.Info);
        own.Label.Should().Be("Call notice waiting for another operator: Synthetic callable bond");
        (await DecideAsync(client, noticeId, approve: true)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await PreviewBlockerAsync(client, noticeId)).Should().Be("NoticeEvidenceUnverified");

        _actor = "reviewer";
        var waiting = (await NoticeItemsAsync(client)).Should().ContainSingle().Subject;
        waiting.Tone.Should().Be(OperatorWorkItemToneDto.Warning);
        waiting.Label.Should().Be("Call notice needs a decision: Synthetic callable bond");
        waiting.TargetRoute.Should().Be($"/portfolio/asset-detail?securityId={SecurityId:D}&tab=cash-flow-scenarios");
        waiting.AuditReference.Should().Be(noticeId.ToString("D"));
        (await DecideAsync(client, noticeId, approve: true)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await NoticeItemsAsync(client)).Should().BeEmpty();

        var result = await PreviewAsync(client, noticeId);
        result.Blockers.Should().BeEmpty();
        var exercise = result.ExerciseCalculations.Should().ContainSingle().Subject;
        exercise.Selection.HypotheticalNotice.Should().BeFalse();
        exercise.DirtyConsideration.Should().Be(1_010m, "1,000 is redeemed at 101 on a coupon date, so nothing has accrued");
        result.Events.Should().NotContain(e => e.Date > new DateOnly(2026, 7, 15), "the bond is fully redeemed at the exercise");
    }

    [Fact]
    public async Task ADecisionSurvivesARestart()
    {
        var noticeId = Guid.NewGuid();
        await using (var app = await CreateAppAsync())
        {
            using var client = app.GetTestClient();
            (await client.PostAsJsonAsync(Notices, Notice(noticeId), Json)).EnsureSuccessStatusCode();
            _actor = "reviewer";
            (await DecideAsync(client, noticeId, approve: false, "The hash is for another document.")).EnsureSuccessStatusCode();
        }

        await using var restarted = await CreateAppAsync();
        using var reader = restarted.GetTestClient();
        var retained = (await reader.GetFromJsonAsync<BondExerciseNoticeDto[]>(Notices, Json))!.Should().ContainSingle().Subject;
        retained.ApprovalState.Should().Be(ExerciseNoticeApprovalState.Rejected);
        retained.DecisionReason.Should().Be("The hash is for another document.");
        (await PreviewBlockerAsync(reader, noticeId)).Should().Be("NoticeEvidenceUnverified");
    }

    [Fact]
    public async Task AViewerCanReadNotices_ButCannotRecordOrDecide_AndIsNotAskedTo()
    {
        await using var app = await CreateAppAsync();
        using var client = app.GetTestClient();
        var noticeId = Guid.NewGuid();
        (await client.PostAsJsonAsync(Notices, Notice(noticeId), Json)).EnsureSuccessStatusCode();

        _actor = "viewer";
        _permissions = UserPermission.ViewSecurityMaster;
        (await client.GetAsync(Notices)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync(Notices, Notice(Guid.NewGuid()), Json)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await DecideAsync(client, noticeId, approve: true)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await NoticeItemsAsync(client)).Should().BeEmpty();
    }

    [Fact]
    public async Task InvalidAndUnknownNoticesAreRefusedWithAReason()
    {
        await using var app = await CreateAppAsync();
        using var client = app.GetTestClient();

        var late = await client.PostAsJsonAsync(Notices, Notice(Guid.NewGuid()) with { NoticeDate = new(2026, 8, 1), ReceivedDate = new(2026, 8, 1) }, Json);
        late.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await late.Content.ReadAsStringAsync()).Should().Contain("cannot follow the exercise date");

        var future = await client.PostAsJsonAsync(Notices, Notice(Guid.NewGuid()) with { ReceivedDate = new(2026, 6, 4) }, Json);
        future.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await future.Content.ReadAsStringAsync()).Should().Contain("received date is in the future");

        var started = System.Diagnostics.Stopwatch.StartNew();
        var unknown = await DecideAsync(client, Guid.NewGuid(), approve: true);
        unknown.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await unknown.Content.ReadAsStringAsync()).Should().Contain("does not exist");
        started.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(4), "an unknown notice is refused without waiting for a file lock");
    }

    [Fact]
    public async Task ADamagedRecordIsReported_AndNeverReadAsAnEmptyList()
    {
        await using var app = await CreateAppAsync();
        using var client = app.GetTestClient();
        (await client.PostAsJsonAsync(Notices, Notice(Guid.NewGuid()), Json)).EnsureSuccessStatusCode();
        var folder = Path.Combine(_root.FullName, "exercise-notices", SecurityId.ToString("N"));
        await File.WriteAllTextAsync(Path.Combine(folder, Guid.NewGuid().ToString("N") + ".json"), "{ damaged");

        (await client.GetAsync(Notices)).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var items = await NoticeItemsAsync(client);
        items.Should().HaveCount(2);
        items.Should().ContainSingle(item => item.Label == "Some exercise notices could not be read");
    }

    [Fact]
    public async Task ASecurityMasterReadFailureCostsOnlyTheName_NotTheInbox()
    {
        await using var app = await CreateAppAsync();
        using var client = app.GetTestClient();
        (await client.PostAsJsonAsync(Notices, Notice(Guid.NewGuid()), Json)).EnsureSuccessStatusCode();
        app.Services.GetRequiredService<ISecurityMasterQueryService>().GetByIdAsync(SecurityId, Arg.Any<CancellationToken>())
            .Returns<SecurityDetailDto?>(_ => throw new TimeoutException("synthetic database timeout"));

        _actor = "reviewer";
        (await NoticeItemsAsync(client)).Should().ContainSingle().Which.Label.Should().Be($"Call notice needs a decision: security {SecurityId:D}");
    }

    [Fact]
    public async Task TheInboxListsTheFirstNotices_AndCountsTheRest()
    {
        await using var app = await CreateAppAsync();
        using var client = app.GetTestClient();
        for (var i = 0; i < 7; i++)
            (await client.PostAsJsonAsync(Notices, Notice(Guid.NewGuid()), Json)).EnsureSuccessStatusCode();

        _actor = "reviewer";
        var items = await NoticeItemsAsync(client);
        items.Should().HaveCount(6);
        items.Should().ContainSingle(item => item.Label == "2 more exercise notices waiting for a decision");
    }

    private static string Notices => $"/api/security-master/{SecurityId}/exercise-notices";

    private static RecordBondExerciseNoticeRequest Notice(Guid noticeId) => new(noticeId, "main", CashFlowExerciseSide.Call,
        new(2026, 6, 1), new(2026, 7, 15), 101m, 1_000m, new string('a', 64), new(2026, 6, 2), "Trustee notice 2026-14");

    private static Task<HttpResponseMessage> DecideAsync(HttpClient client, Guid noticeId, bool approve, string? reason = null)
        => client.PostAsJsonAsync($"{Notices}/{noticeId}/decision", new ExerciseNoticeDecisionRequest(approve, reason), Json);

    private static async Task<ContractualCashFlowResult> PreviewAsync(HttpClient client, Guid noticeId)
    {
        var request = new ContractualCashFlowRequest(new(2026, 6, 2), At.AddMinutes(1), Exercises:
        [
            new(CashFlowExerciseSide.Call, new(2026, 7, 15), "main", new(2026, 7, 15), new(2026, 6, 1), 1_000m,
                HypotheticalNotice: false, NoticeEvidenceId: noticeId.ToString("D"))
        ]);
        var response = await client.PostAsJsonAsync($"/api/security-master/{SecurityId}/cashflow-projections/preview", request, Json);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ContractualCashFlowResult>(Json))!;
    }

    private static async Task<string> PreviewBlockerAsync(HttpClient client, Guid noticeId)
        => (await PreviewAsync(client, noticeId)).Blockers.Should().ContainSingle().Subject.Code;

    private static async Task<OperatorWorkItemDto[]> NoticeItemsAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/workstation/operator/inbox");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var inbox = await response.Content.ReadFromJsonAsync<OperatorInboxDto>(Json);
        return [.. inbox!.Items.Where(item => item.WorkItemId.StartsWith("exercise-notice", StringComparison.Ordinal))];
    }

    private async Task<WebApplication> CreateAppAsync()
    {
        var security = new SecurityDetailDto(SecurityId, "Bond", SecurityStatusDto.Active, "Synthetic callable bond", "USD",
            JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new
            {
                assetClassTermsVersion = 3,
                scheduleConventions = new { couponRateUnit = "Percent" },
                issueDate = "2026-01-15",
                maturity = "2028-01-15",
                par = 1000m,
                couponRate = 5m,
                paymentFrequency = "SemiAnnual",
                dayCount = "ACT/365",
                callSchedule = new[]
                {
                    new { callDate = "2026-07-15", callPrice = 101m, exerciseStyle = "European", priceBasis = "PercentOfPar" }
                }
            }), [], [], 1, At.AddDays(-100), null);
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(security);
        query.GetRecordedByIdAsOfAsync(SecurityId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(security);
        var clock = new FixedClock(At);
        var store = new FileBondExerciseNoticeStore(new StorageOptions { RootPath = _root.FullName }, clock);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddSingleton(query);
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterService>());
        builder.Services.AddSingleton<IBondExerciseNoticeStore>(store);
        builder.Services.AddSingleton<IContractualCashFlowPreviewService>(
            new ContractualCashFlowPreviewService(query, Substitute.For<ISecurityMasterCashFlowService>(), noticeVerifier: store));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = _permissions;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = _actor;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant";
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "company";
            await next();
        });
        app.MapSecurityMasterEndpoints(Json);
        app.MapWorkstationEndpoints(Json);
        await app.StartAsync();
        return app;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
