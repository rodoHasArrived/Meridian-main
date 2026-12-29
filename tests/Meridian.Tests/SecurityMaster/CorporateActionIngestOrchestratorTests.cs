using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Verifies the corporate-action ingest loop: fan-out across providers, cross-provider
/// consensus voting, dedupe against already-recorded actions, and staged handling for
/// announcements below the configured source threshold.
/// </summary>
public sealed partial class CorporateActionIngestOrchestratorTests
{
    private static readonly DateOnly ExDate = new(2026, 8, 14);

    [Fact]
    public async Task IngestAsync_ReviewOnlyConsensusRemainsStagedWithoutAppending()
    {
        var securityId = Guid.NewGuid();
        var eventStore = EmptyEventStore(securityId);
        var orchestrator = CreateOrchestrator(
            securityId,
            eventStore,
            out var commandService,
            new StubProvider("finnhub", Dividend(securityId, "finnhub", 0.24m)),
            new StubProvider("tiingo", Dividend(securityId, "tiingo", 0.24m)));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        result.Applied.Should().Be(0);
        result.Staged.Should().Be(1);
        var proposal = result.Proposals.Should().ContainSingle().Subject;
        proposal.AutoApplied.Should().BeFalse();
        proposal.ProviderReleaseStatus.Should().Be(CorporateActionProviderReleaseStatusDto.ReviewOnly);
        proposal.WinningSource.Should().Be("tiingo");
        proposal.AgreeingSources.Should().BeEquivalentTo("finnhub", "tiingo");
        proposal.DissentingSources.Should().BeEmpty();
        commandService.Requests.Should().BeEmpty();
        await eventStore.DidNotReceive().AppendCorporateActionAsync(
            Arg.Any<CorporateActionDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task IngestAsync_LegacyAppendRequiresAcceptanceEligibleProvidersAndRealEvidence()
    {
        var securityId = Guid.NewGuid();
        var eventStore = EmptyEventStore(securityId);
        var orchestrator = CreateOrchestrator(
            securityId,
            eventStore,
            out var commandService,
            new AcceptanceEligibleStubProvider(
                "provider-a", AcceptanceGradeDividend(securityId, "provider-a", 0.24m)),
            new AcceptanceEligibleStubProvider(
                "provider-b", AcceptanceGradeDividend(securityId, "provider-b", 0.24m)));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        result.Applied.Should().Be(1);
        result.Staged.Should().Be(0);
        result.Proposals.Should().ContainSingle().Which.ProviderReleaseStatus
            .Should().Be(CorporateActionProviderReleaseStatusDto.AcceptanceEligible);
        commandService.Requests.Should().ContainSingle(request =>
            request.SecurityId == securityId
            && request.CorporateAction.DividendPerShare == 0.24m);
    }

    [Fact]
    public async Task IngestAsync_MinorUnitCurrency_IsKeptOrQuarantinedNeverReadAsTheMajorUnit()
    {
        var securityId = Guid.NewGuid();
        var orchestrator = CreateOrchestrator(
            securityId,
            EmptyEventStore(securityId),
            out _,
            new StubProvider("finnhub", Dividend(securityId, "finnhub", 12.5m) with { Currency = "GBp" }),
            new StubProvider("tiingo", Dividend(securityId, "tiingo", 1_250m) with { Currency = "ZAr" }));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        var proposal = result.Proposals.Should().ContainSingle().Subject;
        proposal.Currency.Should().Be("GBX");
        proposal.Amount.Should().Be(12.5m);
        result.Errors.Should().Contain(error => error.Contains("ZAr") && error.Contains("quarantined"));
    }

    [Fact]
    public async Task IngestAsync_StagesDisputedDividend_WithoutAppending()
    {
        var securityId = Guid.NewGuid();
        var eventStore = EmptyEventStore(securityId);
        var orchestrator = CreateOrchestrator(
            securityId,
            eventStore,
            out var commandService,
            new StubProvider("finnhub", Dividend(securityId, "finnhub", 0.24m)),
            new StubProvider("alphavantage", Dividend(securityId, "alphavantage", 0.26m)));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        result.Applied.Should().Be(0);
        result.Staged.Should().Be(2, "economically distinct provider blocks must not be discarded");
        result.Proposals.Should().HaveCount(2);
        result.Proposals.Should().OnlyContain(static proposal => !proposal.AutoApplied);
        result.Proposals.Should().ContainSingle(proposal =>
            proposal.WinningSource == "alphavantage"
            && proposal.Amount == 0.26m
            && proposal.AgreeingSources.Count == 1
            && proposal.AgreeingSources[0] == "alphavantage"
            && proposal.DissentingSources.Count == 1
            && proposal.DissentingSources[0] == "finnhub");
        result.Proposals.Should().ContainSingle(proposal =>
            proposal.WinningSource == "finnhub"
            && proposal.Amount == 0.24m
            && proposal.AgreeingSources.Count == 1
            && proposal.AgreeingSources[0] == "finnhub"
            && proposal.DissentingSources.Count == 1
            && proposal.DissentingSources[0] == "alphavantage");
        commandService.Requests.Should().BeEmpty();
        await eventStore.DidNotReceive().AppendCorporateActionAsync(
            Arg.Any<CorporateActionDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task IngestAsync_ValueKeyPreservesDomainDecimalPrecision()
    {
        var securityId = Guid.NewGuid();
        var orchestrator = CreateOrchestrator(
            securityId,
            EmptyEventStore(securityId),
            out _,
            new StubProvider("provider-a", Dividend(securityId, "provider-a", 0.12345671m)),
            new StubProvider("provider-b", Dividend(securityId, "provider-b", 0.12345672m)));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        result.Proposals.Should().HaveCount(2,
            "G29 value keys must not merge distinct values beyond six decimal places");
        result.Proposals.Select(static proposal => proposal.Amount)
            .Should().BeEquivalentTo(new decimal?[] { 0.12345671m, 0.12345672m });
    }

    [Fact]
    public async Task IngestAsync_QuarantinesSecurityAndProviderIdentityMismatches()
    {
        var securityId = Guid.NewGuid();
        var wrongSecurity = Dividend(Guid.NewGuid(), "provider-a", 0.24m);
        var spoofedProvider = Dividend(securityId, "provider-b", 0.25m);
        var orchestrator = CreateOrchestrator(
            securityId,
            EmptyEventStore(securityId),
            out var commandService,
            new StubProvider("provider-a", wrongSecurity, spoofedProvider));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        result.Proposals.Should().BeEmpty();
        result.Errors.Should().Contain(error => error.Contains("SecurityId", StringComparison.Ordinal));
        result.Errors.Should().Contain(error => error.Contains("spoofed SourceProvider", StringComparison.Ordinal));
        commandService.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task IngestAsync_SkipsActionsAlreadyRecordedInEventStore()
    {
        var securityId = Guid.NewGuid();
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        eventStore.LoadCorporateActionsAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(new[] { ExistingDividendDto(securityId) });
        var orchestrator = CreateOrchestrator(
            securityId,
            eventStore,
            out var commandService,
            new StubProvider("finnhub", Dividend(securityId, "finnhub", 0.24m)),
            new StubProvider("tiingo", Dividend(securityId, "tiingo", 0.24m)));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        result.DuplicatesSkipped.Should().Be(1);
        result.Applied.Should().Be(0);
        result.Proposals.Should().BeEmpty();
        commandService.Requests.Should().BeEmpty();
        await eventStore.DidNotReceive().AppendCorporateActionAsync(
            Arg.Any<CorporateActionDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task IngestAsync_RecordsProviderFailure_AndContinuesWithRemainingProviders()
    {
        var securityId = Guid.NewGuid();
        var eventStore = EmptyEventStore(securityId);
        var orchestrator = CreateOrchestrator(
            securityId,
            eventStore,
            out var commandService,
            new ThrowingProvider("nasdaq"),
            new StubProvider("finnhub", Dividend(securityId, "finnhub", 0.24m)));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        result.Errors.Should().ContainSingle(static error => error.StartsWith("nasdaq/"));
        result.Applied.Should().Be(0);
        result.Staged.Should().Be(1, "single-source announcements stay staged for operator review");
        result.Proposals.Should().ContainSingle();
        commandService.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task IngestAsync_LegacyEmptyFetch_HasUnknownCoverageAndVisibleWarning()
    {
        var securityId = Guid.NewGuid();
        var orchestrator = CreateOrchestrator(securityId, EmptyEventStore(securityId), out _, new LegacyEmptyProvider());

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        result.Proposals.Should().BeEmpty();
        result.FetchOutcomes.Should().ContainSingle().Which.Status.Should().Be(CorporateActionFetchStatus.Unknown);
        result.Errors.Should().ContainSingle().Which.Should().Contain("coverage-unreported");
    }

    [Fact]
    public async Task IngestAsync_CompleteEmptyAndFailedEmpty_RemainDistinctInInbox()
    {
        var securityId = Guid.NewGuid();
        var orchestrator = CreateOrchestrator(securityId, EmptyEventStore(securityId), out _,
            new OutcomeProvider("complete", CorporateActionFetchResult.Complete([])),
            new OutcomeProvider("failed", CorporateActionFetchResult.Failed("unauthorized", 401)));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());
        var inbox = new CorporateActionInboxState();
        inbox.Record(result);

        result.FetchOutcomes.Select(outcome => outcome.Status).Should().Equal(
            CorporateActionFetchStatus.Complete, CorporateActionFetchStatus.Failed);
        result.Errors.Should().ContainSingle().Which.Should().StartWith("failed/");
        inbox.GetInbox().FetchOutcomes.Should().BeEquivalentTo(result.FetchOutcomes);
    }

    [Fact]
    public async Task IngestAsync_PartialProvider_WithholdsObservationsWithCoverageWarning()
    {
        var securityId = Guid.NewGuid();
        var orchestrator = CreateOrchestrator(securityId, EmptyEventStore(securityId), out var commands,
            new OutcomeProvider("partial", new CorporateActionFetchResult(
                [Dividend(securityId, "partial", 0.24m)], CorporateActionFetchStatus.Partial,
                [new("rate-limited", 429, TimeSpan.FromSeconds(20), "splits")])));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        result.FetchOutcomes.Should().ContainSingle().Which.Failures.Should().ContainSingle()
            .Which.RetryAfter.Should().Be(TimeSpan.FromSeconds(20));
        result.Errors.Should().ContainSingle().Which.Should().Contain("Partial").And.Contain("splits:rate-limited");
        result.Staged.Should().Be(0);
        result.Applied.Should().Be(0);
        result.Proposals.Should().BeEmpty();
        result.Errors.Should().ContainSingle().Which.Should().Contain("1 observation(s) withheld");
        commands.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task IngestAsync_ProviderException_DoesNotExposeExceptionText()
    {
        var securityId = Guid.NewGuid();
        var orchestrator = CreateOrchestrator(securityId, EmptyEventStore(securityId), out _, new ThrowingProvider("nasdaq"));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        result.FetchOutcomes.Should().ContainSingle().Which.Status.Should().Be(CorporateActionFetchStatus.Failed);
        result.Errors.Should().ContainSingle().Which.Should().Contain("transport-error").And.NotContain("upstream unavailable");
    }

    [Fact]
    public async Task IngestAsync_DryRun_DoesNotWriteEvenWithConsensus()
    {
        var securityId = Guid.NewGuid();
        var eventStore = EmptyEventStore(securityId);
        var orchestrator = CreateOrchestrator(
            securityId,
            eventStore,
            out var commandService,
            new AcceptanceEligibleStubProvider(
                "provider-a", AcceptanceGradeDividend(securityId, "provider-a", 0.24m)),
            new AcceptanceEligibleStubProvider(
                "provider-b", AcceptanceGradeDividend(securityId, "provider-b", 0.24m)));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest(DryRun: true));

        result.Applied.Should().Be(1, "dry run reports what would be applied");
        commandService.Requests.Should().BeEmpty();
        await eventStore.DidNotReceive().AppendCorporateActionAsync(
            Arg.Any<CorporateActionDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task IngestAsync_DurablePath_PersistsEveryProviderObservationWithoutCollapsingConsensus()
    {
        var securityId = Guid.NewGuid();
        var eventStore = EmptyEventStore(securityId);
        var store = Substitute.For<ISecurityMasterStore>();
        store.LoadActiveAsync(Arg.Any<CancellationToken>())
            .Returns(new[] { MakeProjection(securityId) });
        var operations = Substitute.For<ICorporateActionOperationsService>();
        var recordedRequests = new List<RecordCorporateActionSourceProposalRequestDto>();
        operations.RecordSourceProposalAsync(
                Arg.Any<RecordCorporateActionSourceProposalRequestDto>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.ArgAt<RecordCorporateActionSourceProposalRequestDto>(0);
                recordedRequests.Add(request);
                var now = DateTimeOffset.UtcNow;
                return new CorporateActionSourceProposalDto(
                    request.ProposalId!.Value,
                    request.ProposedAction.SecurityId,
                    request.ProviderIdentity,
                    request.ProposedAction,
                    request.ProposedAction.PayloadSchemaVersion,
                    CorporateActionEconomicFingerprint.Compute(request.ProposedAction),
                    CorporateActionSourceProposalStates.Observed,
                    Version: 1,
                    request.SupersedesProposalId,
                    AcceptedCorporateActionId: null,
                    InitialCaseId: null,
                    request.Actor,
                    now,
                    now,
                    DisplayMetadata: request.DisplayMetadata);
            });
        var orchestrator = new CorporateActionIngestOrchestrator(
            [
                new StubProvider("finnhub", Dividend(securityId, "finnhub", 0.24m)),
                new StubProvider("tiingo", Dividend(securityId, "tiingo", 0.24m)),
            ],
            store,
            eventStore,
            new RecordingCorporateActionCommandService(),
            NullLogger<CorporateActionIngestOrchestrator>.Instance,
            operations);

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        result.Applied.Should().Be(0, "durable ingest never auto-accepts a canonical fact");
        result.Staged.Should().Be(2);
        result.Proposals.Should().HaveCount(2);
        result.Proposals.Select(static proposal => proposal.ObservationSource)
            .Should().BeEquivalentTo("finnhub", "tiingo");
        recordedRequests.Should().HaveCount(2);
        recordedRequests.Select(static request => request.ProviderIdentity.ProviderId)
            .Should().BeEquivalentTo("finnhub", "tiingo");
        recordedRequests.Should().OnlyContain(request =>
            request.DisplayMetadata!.AgreeingSources.Count == 2
            && request.DisplayMetadata.DissentingSources.Count == 0);
    }

    [Fact]
    public async Task IngestAsync_ProviderDissentRetainsFieldValuesAndEvidenceForEverySource()
    {
        var securityId = Guid.NewGuid();
        var providerA = Dividend(securityId, "provider-a", 0.24m) with
        {
            SourceEventId = "announcement-100",
            SourceEventVersion = "v1",
            EvidenceHash = new string('a', 64),
            EvidenceReference = "provider-event://provider-a/announcement-100/v1",
        };
        var providerB = Dividend(securityId, "provider-b", 0.26m) with
        {
            SourceEventId = "announcement-200",
            SourceEventVersion = "v1",
            EvidenceHash = new string('b', 64),
            EvidenceReference = "provider-event://provider-b/announcement-200/v1",
        };
        var orchestrator = CreateDurableOrchestrator(
            securityId,
            out var recordedRequests,
            new StubProvider("provider-a", providerA),
            new StubProvider("provider-b", providerB));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        result.Errors.Should().BeEmpty();
        recordedRequests.Should().HaveCount(2);
        recordedRequests.Should().OnlyContain(request =>
            request.DisplayMetadata != null
            && request.DisplayMetadata.DissentingFields != null);
        foreach (var request in recordedRequests)
        {
            var amountConflict = request.DisplayMetadata!.DissentingFields!
                .Should().ContainSingle(field => field.Field == nameof(CorporateActionDto.DividendPerShare))
                .Subject;
            amountConflict.Candidates.Select(static candidate => candidate.Source)
                .Should().Equal("provider-a", "provider-b");
            amountConflict.Candidates.Select(static candidate => candidate.Value.GetDecimal())
                .Should().Equal(0.24m, 0.26m);
            amountConflict.Candidates.Select(static candidate => candidate.EvidenceReference)
                .Should().Equal(
                    "provider-event://provider-a/announcement-100/v1",
                    "provider-event://provider-b/announcement-200/v1");
        }
    }

    [Fact]
    public async Task IngestAsync_SynthesizedIdentity_UsesDescriptionWithoutInventingEvidence()
    {
        var securityId = Guid.NewGuid();
        var first = Dividend(securityId, "provider-a", 0.24m) with { Description = "Regular dividend series A" };
        var second = Dividend(securityId, "provider-a", 0.24m) with { Description = "Regular dividend series B" };
        var orchestrator = CreateDurableOrchestrator(
            securityId,
            out var recordedRequests,
            new StubProvider("provider-a", first, second));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        result.Errors.Should().BeEmpty();
        recordedRequests.Should().HaveCount(2);
        recordedRequests.Select(static request => request.ProviderIdentity.SourceEventId)
            .Should().OnlyHaveUniqueItems();
        recordedRequests.Should().OnlyContain(request =>
            request.ProviderIdentity.SourceEventVersion.StartsWith("unverified-content-", StringComparison.Ordinal)
            && request.ProviderIdentity.EvidenceHash == null
            && request.ProviderIdentity.EvidenceReference == null
            && request.ProviderIdentity.ReleaseStatus == CorporateActionProviderReleaseStatusDto.ReviewOnly);
    }

    [Fact]
    public async Task IngestAsync_IndistinguishableSynthesizedObservations_FailClosedWithoutPersistence()
    {
        var securityId = Guid.NewGuid();
        var observation = Dividend(securityId, "provider-a", 0.24m);
        var orchestrator = CreateDurableOrchestrator(
            securityId,
            out var recordedRequests,
            new StubProvider("provider-a", observation, observation));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        result.Staged.Should().Be(0);
        result.Errors.Should().ContainSingle(error =>
            error.Contains("identical synthesized identity fields", StringComparison.Ordinal));
        recordedRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task IngestAsync_NativeProviderEventVersions_DistinguishIdenticalSameDayTerms()
    {
        var securityId = Guid.NewGuid();
        var first = Dividend(securityId, "provider-a", 0.24m) with
        {
            SourceEventId = "announcement-100",
            SourceEventVersion = "v1",
        };
        var second = first with { SourceEventId = "announcement-101" };
        var orchestrator = CreateDurableOrchestrator(
            securityId,
            out var recordedRequests,
            new StubProvider("provider-a", first, second));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        result.Errors.Should().BeEmpty();
        result.Staged.Should().Be(2);
        recordedRequests.Select(static request => request.ProviderIdentity.SourceEventId)
            .Should().BeEquivalentTo("announcement-100", "announcement-101");
        recordedRequests.Should().OnlyContain(request => request.ProviderIdentity.SourceEventVersion == "v1");
    }

    [Fact]
    public async Task IngestAsync_SameProviderEventDifferentVersions_StagesBothForDurableChainResolution()
    {
        var securityId = Guid.NewGuid();
        var first = Dividend(securityId, "provider-a", 0.24m) with
        {
            SourceEventId = "announcement-100",
            SourceEventVersion = "v1",
        };
        var second = first with { SourceEventVersion = "v2", Amount = 0.25m };
        var orchestrator = CreateDurableOrchestrator(
            securityId,
            out var recordedRequests,
            new StubProvider("provider-a", first, second));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        result.Errors.Should().BeEmpty();
        recordedRequests.Should().HaveCount(2);
        recordedRequests.Select(static request => request.ProviderIdentity.SourceEventId)
            .Should().OnlyContain(value => value == "announcement-100");
        recordedRequests.Select(static request => request.ProviderIdentity.SourceEventVersion)
            .Should().BeEquivalentTo("v1", "v2");
    }

    [Fact]
    public async Task IngestAsync_ReviewOnlyAdapterCannotSelfElevateThroughCommandContent()
    {
        var securityId = Guid.NewGuid();
        var command = Dividend(securityId, "tiingo", 0.24m) with
        {
            SourceEventId = "event-100",
            SourceEventVersion = "v1",
            EvidenceHash = new string('a', 64),
            EvidenceReference = "provider://event-100/raw",
            ReleaseStatus = CorporateActionProviderReleaseStatusDto.AcceptanceEligible,
        };
        var orchestrator = CreateDurableOrchestrator(
            securityId,
            out var recordedRequests,
            new StubProvider("tiingo", command));

        await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        recordedRequests.Should().ContainSingle();
        recordedRequests[0].ProviderIdentity.ReleaseStatus
            .Should().Be(CorporateActionProviderReleaseStatusDto.ReviewOnly);
    }

    [Fact]
    public async Task IngestAsync_IncompleteAlpacaFetch_IsReportedAndOtherObservationsStayReviewOnly()
    {
        var securityId = Guid.NewGuid();
        // Page one succeeds and names a next page; page two fails.
        var alpaca = CreateAlpacaProvider(request =>
            request.RequestUri!.Query.Contains("page_token=", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : AlpacaJson(
                    """{"corporate_actions":{"cash_dividends":[{"process_date":"2026-08-14","ex_date":"2026-08-14","id":"first","rate":0.24,"symbol":"ACME"}]},"next_page_token":"next-1"}"""));
        var orchestrator = CreateDurableOrchestrator(
            securityId,
            out var recordedRequests,
            alpaca,
            new StubProvider("finnhub", Dividend(securityId, "finnhub", 0.24m)));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        var error = result.Errors.Should().ContainSingle().Subject;
        error.Should().StartWith("alpaca/ACME:");
        error.Should().Contain("incomplete");
        error.Should().Contain("1 observation(s) withheld");
        error.Should().NotContain("test-key").And.NotContain("test-secret");
        result.Applied.Should().Be(0);
        result.Staged.Should().Be(1, "the other provider's observation is still staged for review");
        result.Proposals.Should().ContainSingle().Which.ObservationSource.Should().Be("finnhub");
        result.Proposals.Should().OnlyContain(proposal =>
            !proposal.AutoApplied
            && proposal.ProviderReleaseStatus == CorporateActionProviderReleaseStatusDto.ReviewOnly);
        recordedRequests.Should().ContainSingle();
        recordedRequests.Should().OnlyContain(request =>
            request.ProviderIdentity.ProviderId == "finnhub"
            && request.ProviderIdentity.ReleaseStatus == CorporateActionProviderReleaseStatusDto.ReviewOnly);
    }

    [Fact]
    public async Task IngestAsync_AlpacaWithoutCredentials_IsReportedUnavailableNotAsNoActions()
    {
        var securityId = Guid.NewGuid();
        var alpaca = CreateAlpacaProvider(
            _ => throw new InvalidOperationException("no request is expected without credentials"),
            keyId: string.Empty,
            secretKey: string.Empty);
        var orchestrator = CreateOrchestrator(
            securityId,
            EmptyEventStore(securityId),
            out var commandService,
            alpaca);

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        var error = result.Errors.Should().ContainSingle().Subject;
        error.Should().StartWith("alpaca/ACME:");
        error.Should().Contain("unavailable");
        result.Proposals.Should().BeEmpty();
        result.Applied.Should().Be(0);
        result.Staged.Should().Be(0);
        commandService.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task IngestAsync_CompleteEmptyAlpacaFetch_ReportsNoError()
    {
        var securityId = Guid.NewGuid();
        var alpaca = CreateAlpacaProvider(_ => AlpacaJson("""{"corporate_actions":{},"next_page_token":null}"""));
        var orchestrator = CreateDurableOrchestrator(securityId, out var recordedRequests, alpaca);

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        result.Errors.Should().BeEmpty("a provider with no actions is not a failed fetch");
        result.Proposals.Should().BeEmpty();
        recordedRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task IngestAsync_CompleteAlpacaFetch_StagesObservationAsReviewOnly()
    {
        var securityId = Guid.NewGuid();
        var alpaca = CreateAlpacaProvider(_ => AlpacaJson(
            """{"corporate_actions":{"cash_dividends":[{"process_date":"2026-08-14","ex_date":"2026-08-14","id":"first","rate":0.24,"symbol":"ACME"}]},"next_page_token":null}"""));
        var orchestrator = CreateDurableOrchestrator(securityId, out var recordedRequests, alpaca);

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        result.Errors.Should().BeEmpty();
        result.Applied.Should().Be(0);
        var proposal = result.Proposals.Should().ContainSingle().Subject;
        proposal.ObservationSource.Should().Be("alpaca");
        proposal.AutoApplied.Should().BeFalse();
        proposal.ProviderReleaseStatus.Should().Be(CorporateActionProviderReleaseStatusDto.ReviewOnly);
        recordedRequests.Should().ContainSingle().Which.ProviderIdentity.ReleaseStatus
            .Should().Be(CorporateActionProviderReleaseStatusDto.ReviewOnly);
    }

    [Theory]
    [InlineData(CorporateActionFetchStatus.Incomplete, "incomplete")]
    [InlineData(CorporateActionFetchStatus.Unavailable, "unavailable")]
    public async Task IngestAsync_NotCompleteFetchOutcome_IsAddedToErrorsAndStagesNothingFromThatProvider(
        CorporateActionFetchStatus status,
        string expectedWord)
    {
        var securityId = Guid.NewGuid();
        var outcome = status == CorporateActionFetchStatus.Incomplete
            ? CorporateActionFetchResult.Incomplete("synthetic page failure.", withheldObservationCount: 3)
            : CorporateActionFetchResult.Unavailable("synthetic outage.");
        var orchestrator = CreateOrchestrator(
            securityId,
            EmptyEventStore(securityId),
            out var commandService,
            new OutcomeProvider("provider-a", outcome),
            new StubProvider("provider-b", Dividend(securityId, "provider-b", 0.24m)));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        var error = result.Errors.Should().ContainSingle().Subject;
        error.Should().StartWith("provider-a/ACME:");
        error.Should().Contain(expectedWord).And.Contain(outcome.Reason!);
        result.Proposals.Should().ContainSingle().Which.WinningSource.Should().Be("provider-b");
        result.Proposals.Should().OnlyContain(proposal =>
            !proposal.AutoApplied
            && proposal.ProviderReleaseStatus == CorporateActionProviderReleaseStatusDto.ReviewOnly);
        commandService.Requests.Should().BeEmpty();
    }

    private static AlpacaCorporateActionProvider CreateAlpacaProvider(
        Func<HttpRequestMessage, HttpResponseMessage> respond,
        string keyId = "test-key",
        string secretKey = "test-secret")
    {
        var factory = Substitute.For<IHttpClientFactory>();
        var handler = new StubHttpHandler(respond);
        factory.CreateClient("alpaca-corp-actions").Returns(_ => new HttpClient(handler, disposeHandler: false));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ALPACA_KEY_ID"] = keyId,
                ["ALPACA_SECRET_KEY"] = secretKey,
            })
            .Build();
        return new AlpacaCorporateActionProvider(
            factory,
            configuration,
            NullLogger<AlpacaCorporateActionProvider>.Instance);
    }

    private static HttpResponseMessage AlpacaJson(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    private sealed class OutcomeProvider(string providerId, CorporateActionFetchResult outcome)
        : ICorporateActionProvider
    {
        public string ProviderId => providerId;

        public Task<IReadOnlyList<CorporateActionCommand>> FetchAsync(
            string ticker, Guid securityId, CancellationToken ct = default)
            => throw new InvalidOperationException("Coverage-aware ingestion must use the outcome API.");

        public Task<CorporateActionFetchResult> FetchWithOutcomeAsync(
            string ticker, Guid securityId, CancellationToken ct = default)
            => Task.FromResult(outcome);
    }

    private static CorporateActionIngestOrchestrator CreateOrchestrator(
        Guid securityId,
        ISecurityMasterEventStore eventStore,
        out RecordingCorporateActionCommandService commandService,
        params ICorporateActionProvider[] providers)
    {
        var store = Substitute.For<ISecurityMasterStore>();
        store.LoadActiveAsync(Arg.Any<CancellationToken>())
            .Returns(new[] { MakeProjection(securityId) });
        commandService = new RecordingCorporateActionCommandService();
        return new CorporateActionIngestOrchestrator(
            providers,
            store,
            eventStore,
            commandService,
            NullLogger<CorporateActionIngestOrchestrator>.Instance);
    }

    private static CorporateActionIngestOrchestrator CreateDurableOrchestrator(
        Guid securityId,
        out List<RecordCorporateActionSourceProposalRequestDto> recordedRequests,
        params ICorporateActionProvider[] providers)
    {
        var store = Substitute.For<ISecurityMasterStore>();
        store.LoadActiveAsync(Arg.Any<CancellationToken>())
            .Returns(new[] { MakeProjection(securityId) });
        var operations = Substitute.For<ICorporateActionOperationsService>();
        var captured = new List<RecordCorporateActionSourceProposalRequestDto>();
        recordedRequests = captured;
        operations.RecordSourceProposalAsync(
                Arg.Any<RecordCorporateActionSourceProposalRequestDto>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.ArgAt<RecordCorporateActionSourceProposalRequestDto>(0);
                captured.Add(request);
                var now = DateTimeOffset.UtcNow;
                return new CorporateActionSourceProposalDto(
                    request.ProposalId!.Value,
                    request.ProposedAction.SecurityId,
                    request.ProviderIdentity,
                    request.ProposedAction,
                    request.ProposedAction.PayloadSchemaVersion,
                    CorporateActionEconomicFingerprint.Compute(request.ProposedAction),
                    request.ProviderIdentity.SourceEventVersion.StartsWith(
                        "unverified-content-", StringComparison.Ordinal)
                    || request.ProviderIdentity.ReleaseStatus == CorporateActionProviderReleaseStatusDto.ReviewOnly
                        ? CorporateActionSourceProposalStates.ReviewRequired
                        : CorporateActionSourceProposalStates.Observed,
                    Version: 1,
                    request.SupersedesProposalId,
                    AcceptedCorporateActionId: null,
                    InitialCaseId: null,
                    request.Actor,
                    now,
                    now,
                    DisplayMetadata: request.DisplayMetadata);
            });
        return new CorporateActionIngestOrchestrator(
            providers,
            store,
            EmptyEventStore(securityId),
            new RecordingCorporateActionCommandService(),
            NullLogger<CorporateActionIngestOrchestrator>.Instance,
            operations);
    }

    private static ISecurityMasterEventStore EmptyEventStore(Guid securityId)
    {
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        eventStore.LoadCorporateActionsAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<CorporateActionDto>());
        return eventStore;
    }

    private static CorporateActionCommand Dividend(Guid securityId, string source, decimal amount)
        => new(
            SecurityId: securityId,
            ActionType: "Dividend",
            ExDate: ExDate,
            RecordDate: null,
            PayableDate: ExDate.AddDays(14),
            Amount: amount,
            Currency: "USD",
            SplitFromFactor: null,
            SplitToFactor: null,
            Description: "Quarterly cash dividend",
            SourceProvider: source);

    private static CorporateActionCommand AcceptanceGradeDividend(
        Guid securityId,
        string source,
        decimal amount) =>
        Dividend(securityId, source, amount) with
        {
            SourceEventId = $"{source}-event-100",
            SourceEventVersion = "v1",
            EvidenceHash = new string('a', 64),
            EvidenceReference = $"provider://{source}/corporate-actions/event-100/raw",
        };

    private static CorporateActionDto ExistingDividendDto(Guid securityId)
        => new(
            CorpActId: Guid.NewGuid(),
            SecurityId: securityId,
            EventType: "Dividend",
            ExDate: ExDate,
            PayDate: null,
            DividendPerShare: 0.24m,
            Currency: "USD",
            SplitRatio: null,
            NewSecurityId: null,
            DistributionRatio: null,
            AcquirerSecurityId: null,
            ExchangeRatio: null,
            SubscriptionPricePerShare: null,
            RightsPerShare: null);

    private static SecurityProjectionRecord MakeProjection(Guid securityId)
        => new(
            SecurityId: securityId,
            AssetClass: "Equity",
            Status: SecurityStatusDto.Active,
            DisplayName: "Acme Corp",
            Currency: "USD",
            PrimaryIdentifierKind: "Ticker",
            PrimaryIdentifierValue: "ACME",
            CommonTerms: JsonSerializer.SerializeToElement(new { displayName = "Acme Corp", currency = "USD" }),
            AssetSpecificTerms: JsonSerializer.SerializeToElement(new { schemaVersion = 1 }),
            Provenance: JsonSerializer.SerializeToElement(new { sourceSystem = "test", updatedBy = "codex" }),
            Version: 3,
            EffectiveFrom: DateTimeOffset.UtcNow.AddYears(-1),
            EffectiveTo: null,
            Identifiers: new[]
            {
                new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "ACME", true, DateTimeOffset.UtcNow.AddYears(-1), null, null)
            },
            Aliases: Array.Empty<SecurityAliasDto>());

    private sealed class StubProvider(string providerId, params CorporateActionCommand[] commands)
        : ICorporateActionProvider
    {
        public string ProviderId => providerId;

        public Task<IReadOnlyList<CorporateActionCommand>> FetchAsync(
            string ticker, Guid securityId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CorporateActionCommand>>(commands);

        public Task<CorporateActionFetchResult> FetchWithOutcomeAsync(
            string ticker, Guid securityId, CancellationToken ct = default)
            => Task.FromResult(CorporateActionFetchResult.Complete(commands));
    }

    private sealed class AcceptanceEligibleStubProvider(
        string providerId,
        params CorporateActionCommand[] commands) : ICorporateActionProvider
    {
        public string ProviderId => providerId;

        public CorporateActionProviderReleaseStatusDto ReleaseStatus =>
            CorporateActionProviderReleaseStatusDto.AcceptanceEligible;

        public Task<IReadOnlyList<CorporateActionCommand>> FetchAsync(
            string ticker, Guid securityId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CorporateActionCommand>>(commands);

        public Task<CorporateActionFetchResult> FetchWithOutcomeAsync(
            string ticker, Guid securityId, CancellationToken ct = default)
            => Task.FromResult(CorporateActionFetchResult.Complete(commands));
    }

    private sealed class LegacyEmptyProvider : ICorporateActionProvider
    {
        public string ProviderId => "legacy";

        public Task<IReadOnlyList<CorporateActionCommand>> FetchAsync(
            string ticker, Guid securityId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CorporateActionCommand>>([]);
    }

    private sealed class ThrowingProvider(string providerId) : ICorporateActionProvider
    {
        public string ProviderId => providerId;

        public Task<IReadOnlyList<CorporateActionCommand>> FetchAsync(
            string ticker, Guid securityId, CancellationToken ct = default)
            => throw new HttpRequestException("upstream unavailable");
    }

    private sealed class RecordingCorporateActionCommandService : ISecurityMasterCorporateActionCommandService
    {
        public List<SecurityMasterCorporateActionAppendRequestDto> Requests { get; } = [];

        public Task<SecurityMasterCorporateActionAppendResultDto> AppendAsync(
            SecurityMasterCorporateActionAppendRequestDto request,
            CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult(new SecurityMasterCorporateActionAppendResultDto(
                request.CorporateAction,
                new SecurityMasterCorporateActionAuditDto(
                    $"audit:{request.CorporateAction.CorpActId:D}",
                    request.SecurityId,
                    request.CorporateAction.CorpActId,
                    request.CorporateAction.EventType,
                    request.SourceSystem,
                    request.Actor,
                    DateTimeOffset.UtcNow,
                    request.SourceRecordId,
                    request.Reason,
                    request.CorrelationId)));
        }
    }
}
