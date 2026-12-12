using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Identity.Auth;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Services;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// Guards the path from a saved strategy definition to retained research: a researcher writes the
/// thesis, has the server run and keep research on the saved revision, re-runs it later, and reads
/// a review of whether that revision has the evidence expected before deployment is prepared.
/// Evidence for one revision never counts toward another, and nothing here grants authority to trade.
/// </summary>
public sealed class StrategyBuilderEvidenceEndpointsTests : IDisposable
{
    private const string Base = "/api/workstation/strategy/builder";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly StrategyBuilderThesis Thesis = new(
        "Two preferred shares of one issuer should yield alike, so a wide yield gap closes.",
        "Capture of the gap as it reverts, a few percent per rotation.",
        "The rules add nothing to holding both shares once costs are charged.",
        "Holding both shares",
        "Days to weeks");

    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), "meridian-tests", $"strategy-builder-evidence-{Guid.NewGuid():N}");
    private readonly MutableClock _clock = new(new DateTimeOffset(2026, 3, 2, 14, 0, 0, TimeSpan.Zero));

    public StrategyBuilderEvidenceEndpointsTests() => Directory.CreateDirectory(_dataRoot);

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    [Fact]
    public async Task ImpactReceipt_TracesOnlyResearchThatEvaluatedTheCorrectedTerm()
    {
        var dates = Weekdays(new DateOnly(2016, 1, 4), 24);
        await ImportAsync("DIP", dates, OneDip);
        var securityId = Guid.NewGuid();
        var scope = new SecurityMasterImpactScope("builder-test-tenant", "builder-test-company");
        var before = new SecurityDetailDto(securityId, "Equity", SecurityStatusDto.Active, "Synthetic preferred", "USD",
            JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new { preferredTerms = new { dividendRate = 0.05m, liquidationPreference = new { kind = "Pari" } } }),
            [], [], 7, DateTimeOffset.UnixEpoch, null);
        var revision = new SecurityMasterRevisionRecord(Guid.NewGuid(), securityId, SecurityMasterRevisionStateDto.Draft,
            "research-operator", _clock.GetUtcNow(), _clock.GetUtcNow(), FieldPath: "assetSpecificTerms.preferredTerms",
            FieldValue: """{"dividendRate":0.06,"liquidationPreference":{"kind":"Pari"}}""", FieldValueRecorded: true);
        var projection = new SecurityProjectionRecord(securityId, before.AssetClass, before.Status, before.DisplayName, before.Currency,
            "Ticker", "DIP", before.CommonTerms, before.AssetSpecificTerms, JsonSerializer.SerializeToElement(new { }),
            before.Version, before.EffectiveFrom, null, [], []);
        var after = before with { AssetSpecificTerms = new SecurityMasterProposedTermsBuilder().Build(projection, revision) };
        var receipt = new SecurityMasterImpactPreviewReceipt("security-master-impact-v1", scope, securityId, revision.RevisionId, 7,
            "revision-fingerprint", "canonical-terms-hash", before, after, _clock.GetUtcNow(), _clock.GetUtcNow(),
            new(SecurityImpactCompleteness.Unavailable, [], "fixture", []), [],
            new(SecurityImpactCompleteness.Unavailable, [], "fixture", []), null, null, [], "dependencies", new string('a', 64));
        var security = Substitute.For<ISecurityMasterQueryService>();
        security.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, "DIP", null, Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>())
            .Returns(before);
        security.GetPreferredEquityTermsAsync(securityId, Arg.Any<CancellationToken>()).Returns(
            new PreferredEquityTermsDto(securityId, "Preferred", 0.05m, null, null, null, null, null, null, null, null, null, 7));
        security.GetCorporateActionsAsync(securityId, Arg.Any<CancellationToken>()).Returns(Array.Empty<CorporateActionDto>());
        var previews = Substitute.For<ISecurityMasterImpactPreviewService>();
        previews.GetAsync(scope, receipt.ContentSha256, Arg.Any<CancellationToken>()).Returns(receipt);
        var revisions = Substitute.For<ISecurityMasterRevisionStore>();
        var published = revision with
        {
            State = SecurityMasterRevisionStateDto.Published,
            ReviewedImpactReceiptId = receipt.ContentSha256,
            ReviewedCanonicalVersion = 7
        };
        var denied = published with { RevisionId = Guid.NewGuid(), ReviewedImpactReceiptId = new string('b', 64) };
        var mismatch = published with { RevisionId = Guid.NewGuid() };
        revisions.GetAsync(published.RevisionId, Arg.Any<CancellationToken>()).Returns(published);
        revisions.ListBySecurityAsync(securityId, Arg.Any<CancellationToken>()).Returns([published, denied, mismatch]);
        previews.GetAsync(scope, denied.ReviewedImpactReceiptId!, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<SecurityMasterImpactPreviewReceipt?>(new SecurityMasterImpactPreviewException("ImpactEvidenceAccessDenied", "Denied")));
        var scopes = Substitute.For<ISecurityMasterImpactScopeAccessor>();
        scopes.GetRequired().Returns(scope);

        await using var app = await CreateAppAsync(UserPermission.ManageStrategies | UserPermission.ViewSecurityMaster,
            configure: services =>
            {
                services.AddSingleton(security);
                services.AddSingleton(revisions);
                services.AddSingleton(scopes);
                services.AddSingleton(previews);
            });
        using var client = app.GetTestClient();
        var template = BuyTheDip();
        var definition = template with { Rules = [template.Rules[0] with { Entry = "X.dividend_rate > 0 && X.close < dip_below" }] };
        var saved = await SaveAsync(client, definition);
        var recorded = await RecordAsync(client, saved, new(StrategyBuilderEvidenceKind.Backtest, saved.Revision, DipWindow(dates)));
        var shadowed = await SaveAsync(client, definition with
        {
            Name = "Explicit override",
            Instruments = [definition.Instruments[0] with { Constants = new Dictionary<string, double> { ["dividend_rate"] = 0.05d } }]
        });
        await RecordAsync(client, shadowed, new(StrategyBuilderEvidenceKind.Backtest, shadowed.Revision, DipWindow(dates)));

        var history = await client.GetFromJsonAsync<JsonElement>($"/api/security-master/{securityId}/published-impacts");
        var correction = history.EnumerateArray().Should().ContainSingle().Which;
        correction.GetProperty("revisionId").GetGuid().Should().Be(receipt.RevisionId);
        var receiptId = correction.GetProperty("receiptId").GetString();
        var earlier = await client.GetFromJsonAsync<JsonElement>($"/api/security-master/{securityId}/published-impacts?beforeReceiptId={receiptId}");
        earlier.GetArrayLength().Should().Be(0);
        (await client.GetAsync($"/api/security-master/{securityId}/published-impacts?beforeReceiptId={denied.ReviewedImpactReceiptId}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        var trace = await client.GetFromJsonAsync<JsonElement>($"/api/security-master/impact-previews/{receiptId}/research-lineage");
        var match = trace.GetProperty("matches").EnumerateArray().Should().ContainSingle().Which;
        match.GetProperty("definitionId").GetString().Should().Be(saved.DefinitionId);
        match.GetProperty("evidenceId").GetString().Should().Be(recorded.Evidence!.EvidenceId);
        var retained = await client.GetFromJsonAsync<StrategyBuilderEvidenceRecord>(
            $"{Base}/definitions/{saved.DefinitionId}/research/evidence/{recorded.Evidence.EvidenceId}", Json);
        retained!.DefinitionRevision.Should().Be(saved.Revision);
    }

    [Fact]
    public async Task SavedDefinitionWithNoResearch_IsReportedIncompleteLineByLine_AndGrantsNothing()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var saved = await SaveAsync(client, StrategyDefinitionExamples.PreferredPairRotation());

        var file = await ResearchAsync(client, saved.DefinitionId);

        file.CurrentRevision.Should().Be(saved.Revision);
        file.Thesis.Should().BeNull();
        file.Evidence.Should().BeEmpty();
        file.Review.Outcome.Should().Be(StrategyBuilderReadinessOutcome.EvidenceIncomplete);
        file.Review.Authority.Should().Contain("grants no authority to trade");
        Status(file, "definition").Should().Be(StrategyBuilderReadinessStatus.Satisfied);
        new[] { "thesis", "backtest", "out-of-sample", "cost-sensitivity" }.Select(id => Status(file, id))
            .Should().OnlyContain(status => status == StrategyBuilderReadinessStatus.Missing);
        file.Review.Requirements.Where(requirement => requirement.Mandatory).Select(requirement => requirement.Id)
            .Should().Equal("definition", "thesis", "backtest", "out-of-sample", "cost-sensitivity");
    }

    [Fact]
    public async Task Thesis_IsKeptWithItsHistory_AndNeedsTheResultThatWouldDisproveIt()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var saved = await SaveAsync(client, StrategyDefinitionExamples.PreferredPairRotation());

        var refused = await client.PutAsJsonAsync($"{Base}/definitions/{saved.DefinitionId}/research/thesis", Thesis with { FalsificationCriterion = "  " }, Json);
        var first = await client.PutAsJsonAsync($"{Base}/definitions/{saved.DefinitionId}/research/thesis", Thesis, Json);
        _clock.Advance(TimeSpan.FromDays(1));
        var second = await client.PutAsJsonAsync(
            $"{Base}/definitions/{saved.DefinitionId}/research/thesis", Thesis with { Horizon = "One to three weeks" }, Json);
        var unknown = await client.PutAsJsonAsync($"{Base}/definitions/never-saved/research/thesis", Thesis, Json);

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadFromJsonAsync<StrategyBuilderEvidenceResult>(Json))!.Error.Should().Contain("wrong");
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        second.StatusCode.Should().Be(HttpStatusCode.OK);
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound, "a thesis belongs to a saved definition");

        var file = await ResearchAsync(client, saved.DefinitionId);
        file.ThesisHistory.Select(revision => revision.Sequence).Should().Equal(1, 2);
        file.ThesisHistory[0].Thesis.Horizon.Should().Be("Days to weeks", "rewriting the thesis keeps the earlier one");
        file.Thesis!.Thesis.Horizon.Should().Be("One to three weeks");
        file.Thesis.RecordedBy.Should().Be("strategy-operator");
        file.Thesis.DefinitionRevision.Should().Be(saved.Revision);
        Requirement(file, "thesis").Status.Should().Be(StrategyBuilderReadinessStatus.Satisfied);
        Requirement(file, "thesis").Detail.Should().Contain(Thesis.FalsificationCriterion);
    }

    [Fact]
    public async Task RecordedEvidence_IsWhatTheServerRanOnTheSavedRevision()
    {
        var backtest = await PairWindowAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var definition = StrategyDefinitionExamples.PreferredPairRotation();
        var saved = await SaveAsync(client, definition);
        var direct = await (await client.PostAsJsonAsync($"{Base}/run-backtest", backtest with { Definition = definition }, Json))
            .Content.ReadFromJsonAsync<StrategyBuilderBacktestResponse>(Json);

        var recorded = await RecordAsync(client, saved, new(StrategyBuilderEvidenceKind.Backtest, saved.Revision, backtest, Note: "First look."));

        recorded.Status.Should().Be(StrategyBuilderEvidenceStatus.Recorded);
        var evidence = recorded.Evidence!;
        evidence.DefinitionRevision.Should().Be(saved.Revision);
        evidence.RecordedBy.Should().Be("strategy-operator");
        evidence.RecordedAt.Should().Be(_clock.GetUtcNow());
        evidence.Note.Should().Be("First look.");
        evidence.Assumptions.Should().BeEquivalentTo(backtest, "the window, capital and costs are kept as they were run");
        evidence.Backtest!.Summary.Should().BeEquivalentTo(direct!.Summary, "the retained result is the run itself, not a figure the caller supplied");
        evidence.Backtest.Attribution!.RuleContribution.Should().Be(direct.Summary!.NetPnl - direct.Baseline!.NetPnl);
        evidence.Definition!.Parameters.Should().BeEquivalentTo(definition.Parameters);

        var file = await ResearchAsync(client, saved.DefinitionId);
        var entry = file.Evidence.Should().ContainSingle().Subject;
        entry.Applicability.Should().Be(StrategyBuilderEvidenceApplicability.Current);
        entry.Record.Definition.Should().BeNull("lists leave the definition snapshot out");
        Requirement(file, "backtest").Should().BeEquivalentTo(new
        {
            Status = StrategyBuilderReadinessStatus.Satisfied,
            EvidenceIds = new[] { evidence.EvidenceId }
        });
        Status(file, "reproduction").Should().Be(StrategyBuilderReadinessStatus.Missing, "the backtest has not been run again yet");
    }

    [Theory]
    [InlineData("stale-revision", HttpStatusCode.Conflict)]
    [InlineData("no-revision", HttpStatusCode.BadRequest)]
    [InlineData("own-definition", HttpStatusCode.BadRequest)]
    [InlineData("no-window", HttpStatusCode.BadRequest)]
    [InlineData("no-bars", HttpStatusCode.BadRequest)]
    [InlineData("unknown-definition", HttpStatusCode.NotFound)]
    public async Task Record_RefusedRequestsWriteNothing(string fault, HttpStatusCode expected)
    {
        var backtest = await PairWindowAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var definition = StrategyDefinitionExamples.PreferredPairRotation();
        var saved = await SaveAsync(client, definition);
        var request = fault switch
        {
            "stale-revision" => new StrategyBuilderRecordEvidenceRequest(StrategyBuilderEvidenceKind.Backtest, "an-earlier-revision", backtest),
            "no-revision" => new StrategyBuilderRecordEvidenceRequest(StrategyBuilderEvidenceKind.Backtest, null, backtest),
            "own-definition" => new StrategyBuilderRecordEvidenceRequest(
                StrategyBuilderEvidenceKind.Backtest, saved.Revision, backtest with { Definition = definition with { AllowShort = true } }),
            "no-window" => new StrategyBuilderRecordEvidenceRequest(StrategyBuilderEvidenceKind.Backtest, saved.Revision, null),
            "no-bars" => new StrategyBuilderRecordEvidenceRequest(
                StrategyBuilderEvidenceKind.Backtest, saved.Revision, backtest with { From = new DateOnly(2001, 1, 2), To = new DateOnly(2001, 3, 1) }),
            _ => new StrategyBuilderRecordEvidenceRequest(StrategyBuilderEvidenceKind.Backtest, saved.Revision, backtest)
        };
        var definitionId = fault == "unknown-definition" ? "never-saved" : saved.DefinitionId;

        var response = await client.PostAsJsonAsync($"{Base}/definitions/{definitionId}/research/evidence", request, Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderEvidenceResult>(Json))!;

        response.StatusCode.Should().Be(expected);
        result.Evidence.Should().BeNull();
        result.Error.Should().NotBeNullOrWhiteSpace();
        if (fault == "stale-revision")
            result.CurrentRevision.Should().Be(saved.Revision, "the caller is told which revision is saved now");
        (await ResearchAsync(client, saved.DefinitionId)).Evidence.Should().BeEmpty("a refused request keeps nothing");
        Directory.Exists(Path.Combine(_dataRoot, "strategies", "builder-research")).Should().BeFalse();
    }

    [Theory]
    [InlineData(StrategyBuilderEvidenceKind.WalkForward)]
    [InlineData(StrategyBuilderEvidenceKind.CostSensitivity)]
    [InlineData(StrategyBuilderEvidenceKind.Sweep)]
    [InlineData(StrategyBuilderEvidenceKind.SourceAgreement)]
    public async Task Record_AStudyOverAWindowWithNoTradingDays_IsNotKeptAsEvidence(StrategyBuilderEvidenceKind kind)
    {
        var backtest = await PairWindowAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var saved = await SaveAsync(client, StrategyDefinitionExamples.PreferredPairRotation());
        // The stored bars are from 2016; nothing trades in 2001.
        var empty = backtest with { From = new DateOnly(2001, 1, 2), To = new DateOnly(2001, 12, 28) };
        var request = new StrategyBuilderRecordEvidenceRequest(
            kind, saved.Revision, empty, [new("entry_z", [2, 3])], StrategyBuilderObjective.NetPnl,
            TrainingDays: 100, TestDays: 60, SlippageBasisPoints: [0m, 20m]);

        var response = await client.PostAsJsonAsync($"{Base}/definitions/{saved.DefinitionId}/research/evidence", request, Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderEvidenceResult>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        result.Evidence.Should().BeNull();
        result.Error.Should().NotBeNullOrWhiteSpace();
        (await ResearchAsync(client, saved.DefinitionId)).Evidence.Should().BeEmpty();
    }

    [Fact]
    public async Task EvidenceForOneRevision_DoesNotCountTowardAnother_ButSurvivesARelabel()
    {
        var backtest = await PairWindowAsync(days: 200, 50, 95, 140, 185);
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var definition = StrategyDefinitionExamples.PreferredPairRotation();
        var saved = await SaveAsync(client, definition);
        await client.PutAsJsonAsync($"{Base}/definitions/{saved.DefinitionId}/research/thesis", Thesis, Json);
        var kinds = new[]
        {
            new StrategyBuilderRecordEvidenceRequest(StrategyBuilderEvidenceKind.Backtest, saved.Revision, backtest),
            new StrategyBuilderRecordEvidenceRequest(
                StrategyBuilderEvidenceKind.WalkForward, saved.Revision, backtest, [new("entry_z", [2, 50])],
                StrategyBuilderObjective.NetPnl, TrainingDays: 100, TestDays: 60),
            new StrategyBuilderRecordEvidenceRequest(
                StrategyBuilderEvidenceKind.CostSensitivity, saved.Revision, backtest, SlippageBasisPoints: [0m, 20m, 200m])
        };
        var kept = new List<StrategyBuilderEvidenceRecord>();
        foreach (var request in kinds)
            kept.Add((await RecordAsync(client, saved, request)).Evidence!);

        var complete = await ResearchAsync(client, saved.DefinitionId);
        complete.Evidence.Select(entry => entry.Record.Kind).Should().BeEquivalentTo(
            [StrategyBuilderEvidenceKind.Backtest, StrategyBuilderEvidenceKind.WalkForward, StrategyBuilderEvidenceKind.CostSensitivity]);
        complete.Review.Outcome.Should().NotBe(StrategyBuilderReadinessOutcome.EvidenceIncomplete,
            "the definition, thesis, backtest, walk-forward and cost study are all retained for the saved revision");
        // Each line's standing is read off the retained figures, not off the review itself.
        var outOfSample = kept[1].WalkForward!.OutOfSampleRuleContribution;
        var breakeven = kept[2].CostSensitivity!.BreakevenSlippageBasisPoints;
        var cheapest = kept[2].CostSensitivity!.Levels[0].RuleContribution;
        Status(complete, "backtest").Should().Be(StrategyBuilderReadinessStatus.Satisfied);
        Status(complete, "out-of-sample").Should().Be(
            outOfSample > 0m ? StrategyBuilderReadinessStatus.Satisfied : StrategyBuilderReadinessStatus.ReviewRequired);
        Status(complete, "cost-sensitivity").Should().Be(
            breakeven is { } level ? level > backtest.SlippageBasisPoints ? StrategyBuilderReadinessStatus.Satisfied : StrategyBuilderReadinessStatus.ReviewRequired
            : cheapest > 0m ? StrategyBuilderReadinessStatus.Satisfied : StrategyBuilderReadinessStatus.ReviewRequired);
        Status(complete, "rule-contribution").Should().Be(
            kept[0].Backtest!.Attribution!.RuleContribution > 0m ? StrategyBuilderReadinessStatus.Satisfied : StrategyBuilderReadinessStatus.ReviewRequired);
        Requirement(complete, "out-of-sample").Detail.Should().Contain(string.Create(CultureInfo.InvariantCulture, $"{outOfSample:0.00}"));

        // Renaming the strategy changes its revision but not what it trades.
        var relabelled = await SaveAsync(client, definition with { Description = "Reviewed wording." }, saved);
        relabelled.Revision.Should().NotBe(saved.Revision);
        var afterRelabel = await ResearchAsync(client, saved.DefinitionId);
        afterRelabel.Evidence.Should().OnlyContain(entry => entry.Applicability == StrategyBuilderEvidenceApplicability.LabelOnlyDifference);
        afterRelabel.Review.Outcome.Should().Be(complete.Review.Outcome);
        Requirement(afterRelabel, "backtest").Detail.Should().Contain("what the strategy trades is the same");

        // Changing a parameter changes what it trades: none of the research carries over.
        var entryZ = definition.Parameters["entry_z"];
        var revised = await SaveAsync(
            client,
            definition with { Description = "Reviewed wording.", Parameters = new Dictionary<string, double>(definition.Parameters) { ["entry_z"] = entryZ + 0.5 } },
            relabelled);
        var afterRevision = await ResearchAsync(client, saved.DefinitionId);

        afterRevision.CurrentRevision.Should().Be(revised.Revision);
        afterRevision.Evidence.Should().HaveCount(3).And.OnlyContain(entry => entry.Applicability == StrategyBuilderEvidenceApplicability.Superseded);
        afterRevision.Review.Outcome.Should().Be(StrategyBuilderReadinessOutcome.EvidenceIncomplete);
        new[] { "backtest", "out-of-sample", "cost-sensitivity" }.Select(id => Status(afterRevision, id))
            .Should().OnlyContain(status => status == StrategyBuilderReadinessStatus.Missing);
        Requirement(afterRevision, "backtest").Detail.Should().Contain("3 records for earlier revisions cannot stand in");
        Status(afterRevision, "thesis").Should().Be(StrategyBuilderReadinessStatus.Satisfied, "the thesis is about the idea, not one revision of it");
        afterRevision.Review.SupersededEvidence.Should().Be(3);
        afterRevision.Review.SupersededRevision.Should().Be(saved.Revision);
        afterRevision.Review.ChangesSinceSupersededRevision.Should().BeEquivalentTo(new StrategyDefinitionChange[]
        {
            new("labels", "The description changed.", Economic: false),
            new("parameters", string.Create(CultureInfo.InvariantCulture, $"entry_z changed from {entryZ:R} to {entryZ + 0.5:R}."))
        });

        // The research for the new revision cannot be recorded against the old one.
        var late = await client.PostAsJsonAsync(
            $"{Base}/definitions/{saved.DefinitionId}/research/evidence",
            new StrategyBuilderRecordEvidenceRequest(StrategyBuilderEvidenceKind.Backtest, saved.Revision, backtest), Json);
        late.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task RetainedEvidence_KeepsTheRevisionItEvaluated_AfterTheDefinitionMovesOnAndIsDeleted()
    {
        var backtest = await PairWindowAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var definition = StrategyDefinitionExamples.PreferredPairRotation();
        var saved = await SaveAsync(client, definition);
        var evidence = (await RecordAsync(client, saved, new(StrategyBuilderEvidenceKind.Backtest, saved.Revision, backtest))).Evidence!;
        var revised = await SaveAsync(
            client, definition with { Parameters = new Dictionary<string, double>(definition.Parameters) { ["entry_z"] = 9d } }, saved);

        var kept = await client.GetFromJsonAsync<StrategyBuilderEvidenceRecord>(
            $"{Base}/definitions/{saved.DefinitionId}/research/evidence/{evidence.EvidenceId}", Json);
        (await client.DeleteAsync($"{Base}/definitions/{saved.DefinitionId}?revision={revised.Revision}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var afterDelete = await ResearchAsync(client, saved.DefinitionId);
        var keptAfterDelete = await client.GetFromJsonAsync<StrategyBuilderEvidenceRecord>(
            $"{Base}/definitions/{saved.DefinitionId}/research/evidence/{evidence.EvidenceId}", Json);

        kept!.Definition!.Parameters["entry_z"].Should().Be(definition.Parameters["entry_z"], "the record holds the definition as it was evaluated");
        StrategyDefinitionStore.ComputeRevision(kept.Definition).Should().Be(saved.Revision);
        afterDelete.CurrentRevision.Should().BeNull();
        afterDelete.Review.Outcome.Should().Be(StrategyBuilderReadinessOutcome.DefinitionMissing);
        afterDelete.Evidence.Should().ContainSingle().Which.Applicability.Should().Be(StrategyBuilderEvidenceApplicability.DefinitionMissing);
        keptAfterDelete.Should().BeEquivalentTo(kept, "retiring a definition does not erase what was learned about it");
        (await client.GetAsync($"{Base}/definitions/{saved.DefinitionId}/research/evidence/20260101000000000-deadbeef")).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync($"{Base}/definitions/never-saved/research")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Reproduce_ReportsWhenCorrectedPricesChangeTheResult_AndTheReviewTurnsStale()
    {
        // 3,600 shares bought at a flat 25.00 with no costs: nothing gained or lost.
        var sessions = Weekdays(new DateOnly(2016, 1, 4), 30);
        await ImportAsync("HOLD", sessions, _ => 25m);
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var saved = await SaveAsync(client, new StrategyDefinition
        {
            Name = "Hold",
            Instruments = [new() { Alias = "A", Symbol = "HOLD" }],
            BaseAllocations = [new() { Instrument = "A", Weight = 0.9m }]
        });
        var window = new StrategyBuilderBacktestRequest(
            null, sessions[0], sessions[^1], InitialCash: 100_000m, MaxParticipationRate: 0m,
            SlippageBasisPoints: 0m, CommissionPerShare: 0m, CommissionMinimum: 0m);
        var evidence = (await RecordAsync(client, saved, new(StrategyBuilderEvidenceKind.Backtest, saved.Revision, window))).Evidence!;
        evidence.Backtest!.Summary.NetPnl.Should().Be(0m);
        evidence.Backtest.Summary.FillCount.Should().Be(1);
        var reproduceUrl = $"{Base}/definitions/{saved.DefinitionId}/research/evidence/{evidence.EvidenceId}/reproduce";

        _clock.Advance(TimeSpan.FromDays(2));
        var same = (await (await client.PostAsync(reproduceUrl, null)).Content.ReadFromJsonAsync<StrategyBuilderEvidenceResult>(Json))!.Check!;
        var afterSame = await ResearchAsync(client, saved.DefinitionId);

        // The vendor corrects the last five closes to 26.00: the same 3,600 shares now gain 1.00 each.
        Directory.Delete(Path.Combine(_dataRoot, "HOLD"), recursive: true);
        await ImportAsync("HOLD", sessions, i => i >= 25 ? 26m : 25m);
        _clock.Advance(TimeSpan.FromDays(1));
        var changed = (await (await client.PostAsync(reproduceUrl, null)).Content.ReadFromJsonAsync<StrategyBuilderEvidenceResult>(Json))!.Check!;
        var afterChange = await ResearchAsync(client, saved.DefinitionId);

        same.Outcome.Should().Be(StrategyBuilderReproductionOutcome.Reproduced);
        same.ObservedNetPnl.Should().Be(0m);
        Status(afterSame, "reproduction").Should().Be(StrategyBuilderReadinessStatus.Satisfied);
        Status(afterSame, "backtest").Should().Be(StrategyBuilderReadinessStatus.Satisfied);

        changed.Outcome.Should().Be(StrategyBuilderReproductionOutcome.Diverged);
        changed.RecordedNetPnl.Should().Be(0m);
        changed.ObservedNetPnl.Should().Be(3_600m);
        changed.Detail.Should().Contain("cannot say which", "a different result shows an input changed, not which one");
        Requirement(afterChange, "backtest").Status.Should().Be(StrategyBuilderReadinessStatus.Stale);
        Requirement(afterChange, "backtest").Detail.Should().Contain("0.00 then, 3600.00 when re-run");
        afterChange.Review.Outcome.Should().Be(StrategyBuilderReadinessOutcome.EvidenceIncomplete);
        afterChange.Evidence.Single().LatestCheck!.CheckId.Should().Be(changed.CheckId);
        var unchanged = await client.GetFromJsonAsync<StrategyBuilderEvidenceRecord>(
            $"{Base}/definitions/{saved.DefinitionId}/research/evidence/{evidence.EvidenceId}", Json);
        unchanged.Should().BeEquivalentTo(evidence, "a re-run is kept beside the evidence, which is never rewritten");

        // The bars then go missing: an attempt that cannot run must not clear the divergence already found.
        Directory.Delete(Path.Combine(_dataRoot, "HOLD"), recursive: true);
        _clock.Advance(TimeSpan.FromDays(1));
        var failed = (await (await client.PostAsync(reproduceUrl, null)).Content.ReadFromJsonAsync<StrategyBuilderEvidenceResult>(Json))!.Check!;
        var afterFailure = await ResearchAsync(client, saved.DefinitionId);

        failed.Outcome.Should().Be(StrategyBuilderReproductionOutcome.CouldNotRun);
        failed.ObservedNetPnl.Should().BeNull("a run that did not happen has no result, not a result of zero");
        afterFailure.Evidence.Single().LatestCheck!.CheckId.Should().Be(failed.CheckId);
        afterFailure.Evidence.Single().LatestConclusiveCheck!.CheckId.Should().Be(changed.CheckId);
        Status(afterFailure, "backtest").Should().Be(StrategyBuilderReadinessStatus.Stale);
        Status(afterFailure, "reproduction").Should().Be(StrategyBuilderReadinessStatus.Stale);
    }

    [Fact]
    public async Task DefinitionWithoutTradeRules_CanHoldEveryKindOfEvidence_AndStillBeReviewed()
    {
        var sessions = Weekdays(new DateOnly(2016, 1, 4), 200);
        await ImportAsync("HOLD", sessions, i => 25m + i * 0.01m);
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var saved = await SaveAsync(client, new StrategyDefinition
        {
            Name = "Hold",
            Instruments = [new() { Alias = "A", Symbol = "HOLD" }],
            BaseAllocations = [new() { Instrument = "A", Weight = 0.9m }]
        });
        var window = new StrategyBuilderBacktestRequest(null, sessions[0], sessions[^1], MaxParticipationRate: 0m);

        foreach (var request in new StrategyBuilderRecordEvidenceRequest[]
        {
            new(StrategyBuilderEvidenceKind.Backtest, saved.Revision, window),
            new(StrategyBuilderEvidenceKind.WalkForward, saved.Revision, window, Objective: StrategyBuilderObjective.NetPnl, TrainingDays: 100, TestDays: 60),
            new(StrategyBuilderEvidenceKind.CostSensitivity, saved.Revision, window, SlippageBasisPoints: [0m, 20m])
        })
        {
            await RecordAsync(client, saved, request);
        }

        var file = await ResearchAsync(client, saved.DefinitionId);

        file.Evidence.Should().HaveCount(3);
        Status(file, "rule-contribution").Should().Be(StrategyBuilderReadinessStatus.NotApplicable);
        Status(file, "selection").Should().Be(StrategyBuilderReadinessStatus.NotApplicable);
        // A steadily rising price gains at every cost level and in every later period.
        Requirement(file, "cost-sensitivity").Should().BeEquivalentTo(new { Status = StrategyBuilderReadinessStatus.Satisfied });
        Requirement(file, "cost-sensitivity").Detail.Should().Contain("net result stays positive").And.NotContain("rules");
        Requirement(file, "out-of-sample").Status.Should().Be(StrategyBuilderReadinessStatus.Satisfied);
        Requirement(file, "assumptions").Detail.Should().Contain("share of the day's volume");
    }

    [Fact]
    public async Task Evidence_OlderThanTheReviewAllows_IsStaleUntilTheReviewerAcceptsALongerAge()
    {
        var backtest = await PairWindowAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var saved = await SaveAsync(client, StrategyDefinitionExamples.PreferredPairRotation());
        await RecordAsync(client, saved, new(StrategyBuilderEvidenceKind.Backtest, saved.Revision, backtest));

        _clock.Advance(TimeSpan.FromDays(90));
        var onTheLimit = await ResearchAsync(client, saved.DefinitionId);
        _clock.Advance(TimeSpan.FromDays(1));
        var pastTheLimit = await ResearchAsync(client, saved.DefinitionId);
        var longerAge = await client.GetFromJsonAsync<StrategyBuilderResearchFile>(
            $"{Base}/definitions/{saved.DefinitionId}/research?maxEvidenceAgeDays=365", Json);

        Status(onTheLimit, "backtest").Should().Be(StrategyBuilderReadinessStatus.Satisfied);
        pastTheLimit.Review.MaxEvidenceAgeDays.Should().Be(90);
        Requirement(pastTheLimit, "backtest").Status.Should().Be(StrategyBuilderReadinessStatus.Stale);
        Requirement(pastTheLimit, "backtest").Detail.Should().Contain("more than 90 days ago");
        Status(longerAge!, "backtest").Should().Be(StrategyBuilderReadinessStatus.Satisfied);
        (await client.GetAsync($"{Base}/definitions/{saved.DefinitionId}/research?maxEvidenceAgeDays=0")).StatusCode
            .Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Sweep_IsKeptForTheVariantsTried_AndFlaggedWhenTheSavedParametersAreNotTheOnesItChose()
    {
        var backtest = await PairWindowAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var definition = StrategyDefinitionExamples.PreferredPairRotation();
        var saved = await SaveAsync(client, definition);

        var recorded = await RecordAsync(client, saved, new(
            StrategyBuilderEvidenceKind.Sweep, saved.Revision, backtest,
            [new("entry_z", [definition.Parameters["entry_z"] + 40d, definition.Parameters["entry_z"] + 41d])],
            StrategyBuilderObjective.ClosedTradePnl, PriorTrials: 7));
        var file = await ResearchAsync(client, saved.DefinitionId);

        recorded.Evidence!.Sweep!.Runs.Should().Be(2);
        recorded.Evidence.Sweep.PriorTrials.Should().Be(7);
        recorded.Evidence.Sweep.SelectedParameters.Should().ContainKey("entry_z");
        var selection = Requirement(file, "selection");
        selection.Mandatory.Should().BeFalse();
        selection.Status.Should().Be(StrategyBuilderReadinessStatus.ReviewRequired);
        selection.Detail.Should().Contain("9 variants").And.Contain("entry_z").And.Contain("another variant");
    }

    [Fact]
    public async Task SourceComparison_OfTwoSourcesThatAgree_SatisfiesItsLine_UntilAParameterChanges()
    {
        // Both sources close at 80 on session 10 and at 100 the day after: 50,000 / 80 = 625 shares
        // bought at 100 and sold at 99 three days later, a loss of 625 on each source.
        var sessions = Weekdays(new DateOnly(2021, 3, 1), 30);
        await StoreSourceAsync("DIP", "ALPHA", sessions, OneDip);
        await StoreSourceAsync("DIP", "BETA", sessions, OneDip);
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var definition = BuyTheDip();
        var saved = await SaveAsync(client, definition);

        var recorded = await RecordAsync(client, saved, new(
            StrategyBuilderEvidenceKind.SourceAgreement, saved.Revision, DipWindow(sessions), PriceToleranceBasisPoints: 25m, Sources: ["alpha", "beta"]));
        var file = await ResearchAsync(client, saved.DefinitionId);

        recorded.Status.Should().Be(StrategyBuilderEvidenceStatus.Recorded);
        recorded.Evidence!.SourceAgreement.Should().BeEquivalentTo(
            new StrategyBuilderSourceEvidence(
                25m,
                [
                    new("ALPHA", StrategyBuilderProviderRunStatus.Ran, -625m, -0.00625m, 1, 1, -625m),
                    new("BETA", StrategyBuilderProviderRunStatus.Ran, -625m, -0.00625m, 1, 1, -625m)
                ],
                [new("ALPHA", "BETA", StrategyBuilderProviderAgreement.Identical, 1, 0, 0, 0, 0m, 0m, false, false, 30, 0, 0, 0, 0m)
                {
                    Impact = new(30, 0, 0, 0, 0, null, null, new(new DateOnly(2021, 4, 9), 99375m, 99375m),
                        0.00625m, 0.00625m, 2, 2, 0, null, 0m, 0m)
                }],
                ["ALPHA", "BETA"]),
            options => options.WithStrictOrdering());
        file.UnreadableRecords.Should().Be(0);
        file.Evidence.Should().ContainSingle().Which.Record.SourceAgreement.Should().BeEquivalentTo(recorded.Evidence.SourceAgreement);
        Requirement(file, "source-agreement").Should().BeEquivalentTo(new
        {
            Mandatory = false,
            Status = StrategyBuilderReadinessStatus.Satisfied,
            Detail = "ALPHA and BETA made the same 1 trade; 0 of 30 shared days are disputed at 25 bp. The net result is the same. "
                + "Only daily closes are compared, and agreement between sources does not show that either is correct.",
            EvidenceIds = new[] { recorded.Evidence.EvidenceId }
        });
        file.Review.Outcome.Should().Be(StrategyBuilderReadinessOutcome.EvidenceIncomplete, "the mandatory evidence is still missing");

        // Moving the threshold changes what the strategy trades, so the comparison no longer describes it.
        var revised = await SaveAsync(
            client, definition with { Parameters = new Dictionary<string, double> { ["dip_below"] = 90d } }, saved);
        var afterRevision = await ResearchAsync(client, saved.DefinitionId);

        afterRevision.CurrentRevision.Should().Be(revised.Revision);
        afterRevision.Evidence.Should().ContainSingle().Which.Applicability.Should().Be(StrategyBuilderEvidenceApplicability.Superseded);
        Requirement(afterRevision, "source-agreement").Should().BeEquivalentTo(new
        {
            Status = StrategyBuilderReadinessStatus.Missing,
            EvidenceIds = Array.Empty<string>()
        });
        afterRevision.Review.SupersededEvidence.Should().Be(1);
    }

    [Fact]
    public async Task SourceComparison_WithOneStoredSource_IsKept_AndItsLineNeedsReview()
    {
        var sessions = Weekdays(new DateOnly(2021, 3, 1), 30);
        await StoreSourceAsync("DIP", "ALPHA", sessions, OneDip);
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var saved = await SaveAsync(client, BuyTheDip());

        var recorded = await RecordAsync(client, saved, new(StrategyBuilderEvidenceKind.SourceAgreement, saved.Revision, DipWindow(sessions)));
        var file = await ResearchAsync(client, saved.DefinitionId);

        recorded.Evidence!.SourceAgreement!.PriceToleranceBasisPoints.Should().Be(10m, "the study's default applies when the request names none");
        recorded.Evidence.SourceAgreement.Sources.Should().ContainSingle().Which.Should().Be(
            new StrategyBuilderSourceRunEvidence("ALPHA", StrategyBuilderProviderRunStatus.Ran, -625m, -0.00625m, 1, 1, -625m));
        recorded.Evidence.SourceAgreement.Comparisons.Should().BeEmpty();
        var line = Requirement(file, "source-agreement");
        line.Status.Should().Be(StrategyBuilderReadinessStatus.ReviewRequired, "one source is a comparison that could not be made, not agreement");
        line.Detail.Should().Be(
            "The comparison ran on one source only (ALPHA), so the result's dependence on its data source cannot be assessed. "
            + "This is not agreement between sources.");
        line.EvidenceIds.Should().Equal(recorded.Evidence.EvidenceId);
    }

    [Fact]
    public async Task SourceComparison_NamingASourceThatIsNotStored_IsRefusedAndKeepsNothing()
    {
        var sessions = Weekdays(new DateOnly(2021, 3, 1), 30);
        await StoreSourceAsync("DIP", "ALPHA", sessions, OneDip);
        await StoreSourceAsync("DIP", "BETA", sessions, OneDip);
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var saved = await SaveAsync(client, BuyTheDip());

        var response = await client.PostAsJsonAsync(
            $"{Base}/definitions/{saved.DefinitionId}/research/evidence",
            new StrategyBuilderRecordEvidenceRequest(StrategyBuilderEvidenceKind.SourceAgreement, saved.Revision, DipWindow(sessions), Sources: ["ALPHA", "GAMMA"]),
            Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderEvidenceResult>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        result.Status.Should().Be(StrategyBuilderEvidenceStatus.Refused);
        result.Evidence.Should().BeNull();
        result.Error.Should().Contain("GAMMA").And.Contain("Stored sources: ALPHA, BETA");
        (await ResearchAsync(client, saved.DefinitionId)).Evidence.Should().BeEmpty();
        Directory.Exists(Path.Combine(_dataRoot, "strategies", "builder-research")).Should().BeFalse("a refused request keeps nothing");
    }

    [Fact]
    public async Task ViewOnlyOperator_CanReadResearchButNotRecordIt_AndAnotherTenantSeesNone()
    {
        var backtest = await PairWindowAsync();
        await using var owner = await CreateAppAsync(UserPermission.ManageStrategies);
        await using var viewer = await CreateAppAsync(UserPermission.ViewStrategies);
        await using var other = await CreateAppAsync(UserPermission.ManageStrategies, tenant: "another-tenant");
        var saved = await SaveAsync(owner.GetTestClient(), StrategyDefinitionExamples.PreferredPairRotation());
        var evidence = (await RecordAsync(owner.GetTestClient(), saved, new(StrategyBuilderEvidenceKind.Backtest, saved.Revision, backtest))).Evidence!;
        var research = $"{Base}/definitions/{saved.DefinitionId}/research";

        var view = viewer.GetTestClient();
        (await view.GetAsync(research)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await view.GetAsync($"{research}/evidence/{evidence.EvidenceId}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await view.PutAsJsonAsync($"{research}/thesis", Thesis, Json)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await view.PostAsJsonAsync($"{research}/evidence", new StrategyBuilderRecordEvidenceRequest(StrategyBuilderEvidenceKind.Backtest, saved.Revision, backtest), Json))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await view.PostAsync($"{research}/evidence/{evidence.EvidenceId}/reproduce", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var stranger = other.GetTestClient();
        (await stranger.GetAsync(research)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await stranger.GetAsync($"{research}/evidence/{evidence.EvidenceId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await stranger.PostAsync($"{research}/evidence/{evidence.EvidenceId}/reproduce", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ResearchAsync(owner.GetTestClient(), saved.DefinitionId)).Evidence.Single().LatestCheck.Should().BeNull();
    }

    private static StrategyBuilderReadinessRequirement Requirement(StrategyBuilderResearchFile file, string id) =>
        file.Review.Requirements.Single(requirement => requirement.Id == id);

    private static StrategyBuilderReadinessStatus Status(StrategyBuilderResearchFile file, string id) => Requirement(file, id).Status;

    private static async Task<StrategyBuilderResearchFile> ResearchAsync(HttpClient client, string definitionId) =>
        (await client.GetFromJsonAsync<StrategyBuilderResearchFile>($"{Base}/definitions/{definitionId}/research", Json))!;

    private static async Task<StrategyBuilderEvidenceResult> RecordAsync(
        HttpClient client, StrategyBuilderSavedDefinition saved, StrategyBuilderRecordEvidenceRequest request)
    {
        var response = await client.PostAsJsonAsync($"{Base}/definitions/{saved.DefinitionId}/research/evidence", request, Json);
        var result = await response.Content.ReadFromJsonAsync<StrategyBuilderEvidenceResult>(Json);
        response.StatusCode.Should().Be(HttpStatusCode.OK, result?.Error);
        return result!;
    }

    private static async Task<StrategyBuilderSavedDefinition> SaveAsync(
        HttpClient client, StrategyDefinition definition, StrategyBuilderSavedDefinition? previous = null)
    {
        var response = await client.PostAsJsonAsync(
            $"{Base}/definitions", new StrategyBuilderSaveRequest(definition, previous?.DefinitionId, previous?.Revision), Json);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<StrategyBuilderSaveResponse>(Json))!.Saved;
    }

    /// <summary>Imports the preferred pair and returns the window to research it over, with no definition attached.</summary>
    private async Task<StrategyBuilderBacktestRequest> PairWindowAsync(int days = 70, params int[] dislocations)
    {
        var sessions = Weekdays(new DateOnly(2016, 1, 4), days);
        var gaps = dislocations.Length > 0 ? dislocations : [50];
        await ImportAsync("PCG-PA", sessions, i => gaps.Contains(i) ? 21.00m : 25m + 1.2m * (decimal)Math.Sin(i * 1.3));
        await ImportAsync("PCG-PB", sessions, _ => 23m);
        return new StrategyBuilderBacktestRequest(null, sessions[0], sessions[^1], InitialCash: 25_000m);
    }

    private async Task<WebApplication> CreateAppAsync(UserPermission permissions, string tenant = "builder-test-tenant",
        Action<IServiceCollection>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new StrategyDefinitionStore(_dataRoot, _clock));
        builder.Services.AddSingleton(new StrategyBuilderDividendStore(_dataRoot));
        builder.Services.AddSingleton(sp => new StrategyBuilderBacktestService(
            _ => new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions())),
            _dataRoot,
            new StrategyBuilderReferenceService(sp.GetService<ISecurityMasterQueryService>()),
            sp.GetRequiredService<StrategyBuilderDividendStore>()));
        builder.Services.AddSingleton(sp => new StrategyBuilderResearchService(sp.GetRequiredService<StrategyBuilderBacktestService>()));
        builder.Services.AddSingleton(new StrategyBuilderEvidenceStore(_dataRoot));
        builder.Services.AddSingleton(sp => new StrategyBuilderEvidenceService(
            sp.GetRequiredService<StrategyDefinitionStore>(),
            sp.GetRequiredService<StrategyBuilderEvidenceStore>(),
            sp.GetRequiredService<StrategyBuilderBacktestService>(),
            sp.GetRequiredService<StrategyBuilderResearchService>(),
            _clock));

        configure?.Invoke(builder.Services);
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "strategy-operator";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "builder-test-company";
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = tenant;
            await next();
        });
        app.MapWorkstationEndpoints(Json);
        await app.StartAsync();
        return app;
    }

    private async Task ImportAsync(string symbol, IReadOnlyList<DateOnly> sessions, Func<int, decimal> close)
    {
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var i = 0; i < sessions.Count; i++)
        {
            var price = Math.Round(close(i), 2);
            csv.Append(CultureInfo.InvariantCulture,
                $"{sessions[i]:yyyy-MM-dd},{price},{price + 0.10m},{price - 0.10m},{price},5000\n");
        }

        var path = Path.Combine(_dataRoot, $"{symbol}.csv");
        await File.WriteAllTextAsync(path, csv.ToString());
        await CsvHistoricalBarImporter.ImportAsync(path, _dataRoot, symbol, priceBasis: HistoricalPriceBasis.Raw);
        File.Delete(path);
    }

    /// <summary>Buys half the portfolio in X the day after a close below <c>dip_below</c> and sells three days later.</summary>
    private static StrategyDefinition BuyTheDip() => new()
    {
        Name = "Buy the dip",
        Instruments = [new() { Alias = "X", Symbol = "DIP" }],
        Parameters = new Dictionary<string, double> { ["dip_below"] = 95d },
        Rules =
        [
            new()
            {
                Name = "dip",
                Entry = "X.close < dip_below",
                Notional = "0.5 * portfolio_value",
                Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
                Exits = [new() { Reason = "time", When = "holding_days >= 3" }]
            }
        ]
    };

    /// <summary>100 throughout, except 80 on session 10 and 99 on sessions 12 to 16.</summary>
    private static decimal OneDip(int session) => session switch
    {
        10 => 80m,
        >= 12 and <= 16 => 99m,
        _ => 100m
    };

    /// <summary>The whole stored window on 100,000 with no costs and no volume cap.</summary>
    private static StrategyBuilderBacktestRequest DipWindow(IReadOnlyList<DateOnly> sessions) =>
        new(null, sessions[0], sessions[^1], InitialCash: 100_000m, MaxParticipationRate: 0m, SlippageBasisPoints: 0m,
            CommissionPerShare: 0m, CommissionMinimum: 0m, CorporateActions: StrategyBuilderCorporateActionSource.CashEventsOnly);

    /// <summary>
    /// Stores one source's daily bars beside whatever the symbol already has, every bar with the
    /// same open, high, low and close. The CSV import refuses a second set for a symbol, so the
    /// events are written in the stored shape directly.
    /// </summary>
    private async Task StoreSourceAsync(string symbol, string source, IReadOnlyList<DateOnly> sessions, Func<int, decimal> close)
    {
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var i = 0; i < sessions.Count; i++)
        {
            var price = close(i);
            csv.Append(CultureInfo.InvariantCulture, $"{sessions[i]:yyyy-MM-dd},{price},{price},{price},{price},1000000\n");
        }

        using var reader = new StringReader(csv.ToString());
        var bars = CsvHistoricalBarImporter.Parse(reader, symbol, source, HistoricalPriceBasis.Raw);
        var directory = Path.Combine(_dataRoot, symbol, "HistoricalBar");
        Directory.CreateDirectory(directory);
        var lines = bars.Select(bar => JsonSerializer.Serialize(
            MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, source, bar.SequenceNumber),
            MarketDataJsonContext.HighPerformanceOptions));
        await File.WriteAllLinesAsync(Path.Combine(directory, $"bars_{source.ToLowerInvariant()}_{sessions[0]:yyyy-MM-dd}.jsonl"), lines);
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

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
