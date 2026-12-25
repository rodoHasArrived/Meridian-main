using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Tests.Strategies;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Tokens = Meridian.Contracts.Workstation.InvestmentThesisTokens;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    private static Action<IServiceCollection> RegisterThesisServices(string root) => services =>
    {
        RegisterRunReadServices(services);
        services.AddSingleton<IInvestmentThesisStore>(new JsonlInvestmentThesisStore(root));
        services.AddSingleton(sp => new InvestmentThesisService(
            sp.GetRequiredService<IStrategyRepository>(), sp.GetRequiredService<IInvestmentThesisStore>()));
    };

    private static string NewThesisRoot() =>
        Path.Combine(Path.GetTempPath(), "meridian-tests", "theses-http", Guid.NewGuid().ToString("N"));

    private static StateInvestmentThesisRequest ThesisRequest(string? candidateRunId) => new(
        Title: "Momentum persists",
        Rationale: "Investors under-react to gradual news.",
        InvalidatedBy: "A research drawdown beyond 10%.",
        Criteria:
        [
            new(Tokens.MeasureTotalReturn, 0.10m, Tokens.StageResearch),
            new(Tokens.MeasureMaxDrawdown, 0.10m, Tokens.StageResearch),
            new(Tokens.MeasureMaxDrawdown, 0.12m, Tokens.StageDeployed)
        ],
        CandidateRunId: candidateRunId);

    [Fact]
    public async Task InvestmentThesis_OverHttp_IsStatedReadFromItsRunAndConcluded()
    {
        var root = NewThesisRoot();
        await using var app = await CreateAppAsync(RegisterThesisServices(root), currentUserPermissions: UserPermission.ManageStrategies);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        // Research: return 13.1% (>= 10% met), drawdown 8% (<= 10% met). Paper: drawdown 10% (<= 12% met).
        await store.RecordRunAsync(StrategyRunResearchComparisonTests.Research().WithStrategyArtifact(InvestmentThesisTests.Version('a')) with { ParameterSet = null });
        await store.RecordRunAsync(StrategyRunResearchComparisonTests.Paper().WithStrategyArtifact(InvestmentThesisTests.Version('a')) with { ParameterSet = null });
        var client = app.GetTestClient();

        var stated = await client.PostAsJsonAsync("/api/workstation/theses", ThesisRequest("bt-1"), ServerJsonOptions);
        stated.StatusCode.Should().Be(HttpStatusCode.OK, await stated.Content.ReadAsStringAsync());
        var thesis = (await stated.Content.ReadFromJsonAsync<InvestmentThesisDto>(ServerJsonOptions))!;
        thesis.Current.StatedBy.Should().Be("ops-user", "the record names the signed-in caller, not a value from the request");
        var candidate = thesis.Candidates.Single();
        candidate.Research!.Readings.Select(r => (r.Observed, r.Reading)).Should().Equal(
            (0.131m, Tokens.ReadingMet), (0.08m, Tokens.ReadingMet));
        candidate.Deployed!.RunId.Should().Be("paper-1");
        candidate.Deployed.Readings.Single().Should().Match<InvestmentThesisCriterionReadingDto>(
            r => r.Observed == 0.10m && r.Reading == Tokens.ReadingMet);

        var fromRun = await client.GetFromJsonAsync<StrategyRunThesesDto>("/api/workstation/runs/paper-1/theses", ServerJsonOptions);
        fromRun!.Theses.Single().Should().Match<StrategyRunThesisLinkDto>(
            link => link.ThesisId == thesis.ThesisId && link.Relation == Tokens.RelationCandidateVersion);

        var staleConclusion = await client.PostAsJsonAsync($"/api/workstation/theses/{thesis.ThesisId}/conclusions",
            new ConcludeInvestmentThesisRequest(Tokens.ConclusionSupportedSoFar, "Meets the criteria.", "stale"), ServerJsonOptions);
        staleConclusion.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var concluded = await client.PostAsJsonAsync($"/api/workstation/theses/{thesis.ThesisId}/conclusions",
            new ConcludeInvestmentThesisRequest(Tokens.ConclusionSupportedSoFar, "Meets the criteria.", thesis.EvidenceFingerprint), ServerJsonOptions);
        concluded.StatusCode.Should().Be(HttpStatusCode.OK, await concluded.Content.ReadAsStringAsync());

        var read = await client.GetFromJsonAsync<InvestmentThesisDto>($"/api/workstation/theses/{thesis.ThesisId}", ServerJsonOptions);
        read!.Status.Should().Be(Tokens.StatusConcluded);
        read.Conclusion!.ConcludedBy.Should().Be("ops-user");
        var list = await client.GetFromJsonAsync<InvestmentThesisListDto>("/api/workstation/theses", ServerJsonOptions);
        list!.Theses.Single().LatestConclusion.Should().Be(Tokens.ConclusionSupportedSoFar);

        // This host registers no way to check orders and positions, so the route refuses and says why.
        var retired = await client.PostAsJsonAsync($"/api/workstation/theses/{thesis.ThesisId}/retirements",
            new RetireStrategyVersionRequest(read.Candidates.Single().Candidate.CandidateId, "Costs.", read.EvidenceFingerprint), ServerJsonOptions);
        retired.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await retired.Content.ReadAsStringAsync()).Should().Contain("cannot check the version");

        // Recording a thesis and concluding it left the run exactly as it was: no approval, no lifecycle event.
        var paper = await store.GetRunByIdAsync("paper-1");
        paper!.LastLifecycleEvent.Should().Be(StrategyRunResearchComparisonTests.Paper().LastLifecycleEvent);
        paper.ApprovalReferences.Should().BeEmpty();
    }

    [Fact]
    public async Task InvestmentThesis_OverHttp_WritesNeedManageStrategies_AndRefusalsNameTheirReasons()
    {
        var root = NewThesisRoot();
        await using (var manager = await CreateAppAsync(RegisterThesisServices(root), currentUserPermissions: UserPermission.ManageStrategies))
        {
            var client = manager.GetTestClient();
            var invalid = await client.PostAsJsonAsync("/api/workstation/theses",
                new StateInvestmentThesisRequest("Untested idea", null), ServerJsonOptions);
            invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            using var body = JsonDocument.Parse(await invalid.Content.ReadAsStringAsync());
            body.RootElement.GetProperty("errors").EnumerateArray().Select(e => e.GetString())
                .Should().Contain(e => e!.StartsWith("State the economic rationale"));

            (await client.PostAsJsonAsync("/api/workstation/theses", ThesisRequest("no-such-run"), ServerJsonOptions))
                .StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await client.GetAsync("/api/workstation/theses/thesis-unknown")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.PostAsJsonAsync("/api/workstation/theses/thesis-unknown/candidates",
                new LinkInvestmentThesisCandidateRequest("no-such-run"), ServerJsonOptions))
                .StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await client.GetAsync("/api/workstation/runs/no-such-run/theses")).StatusCode.Should().Be(HttpStatusCode.NotFound);

            (await client.PostAsJsonAsync("/api/workstation/theses", ThesisRequest(null), ServerJsonOptions))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await using var reader = await CreateAppAsync(RegisterThesisServices(root), currentUserPermissions: UserPermission.ViewStrategies);
        var list = await reader.GetTestClient().GetFromJsonAsync<InvestmentThesisListDto>("/api/workstation/theses", ServerJsonOptions);
        var thesisId = list!.Theses.Single().ThesisId;
        (await reader.GetTestClient().PostAsJsonAsync("/api/workstation/theses", ThesisRequest(null), ServerJsonOptions))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await reader.GetTestClient().PostAsJsonAsync($"/api/workstation/theses/{thesisId}/conclusions",
            new ConcludeInvestmentThesisRequest(Tokens.ConclusionWithdrawn, "No.", "x"), ServerJsonOptions))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        await using var denied = await CreateAppAsync(RegisterThesisServices(root), currentUserPermissions: UserPermission.ViewTrades);
        (await denied.GetTestClient().GetAsync("/api/workstation/theses")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await denied.GetTestClient().GetAsync($"/api/workstation/theses/{thesisId}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        await using var otherCompany = await CreateAppAsync(RegisterThesisServices(root),
            currentUserPermissions: UserPermission.ViewStrategies, currentUserCompanyId: "another-company");
        (await otherCompany.GetTestClient().GetAsync($"/api/workstation/theses/{thesisId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await otherCompany.GetTestClient().GetFromJsonAsync<InvestmentThesisListDto>("/api/workstation/theses", ServerJsonOptions))!
            .Theses.Should().BeEmpty();
    }
}
