using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster.CorporateActions;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Meridian.Tests.Infrastructure.Providers;
using Meridian.Tests.TestHelpers;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.SecurityMaster;

public sealed partial class CorporateActionIngestOrchestratorTests
{
    [Fact]
    public async Task FinnhubCorrections_KeepSyntheticIdentityAndChangeVersionWithoutAuthorizingAccounting()
    {
        var id = Guid.NewGuid();
        const string row = """{"symbol":"ACME","date":"2024-01-02","amount":0.375,"adjustedAmount":0.125,"declarationDate":"2023-12-15"}""";
        var original = await StageFinnhubAsync(id, row);
        var correction = await StageFinnhubAsync(id, row.Replace("0.125", "0.25"));

        original.ProviderIdentity.SourceEventId.Should().StartWith("evidence-");
        correction.ProviderIdentity.SourceEventId.Should().Be(original.ProviderIdentity.SourceEventId);
        correction.ProviderIdentity.SourceEventVersion.Should().NotBe(original.ProviderIdentity.SourceEventVersion);
        correction.ClaimedEconomicFingerprint.Should().Be(original.ClaimedEconomicFingerprint);
        correction.ProposedAction.DividendPerShare.Should().Be(0.375m);
        correction.ProposedAction.Currency.Should().BeNull();
        correction.ProposedAction.SourceEvidence!.ReportedTerms!.AdjustedAmount.Should().Be(0.25m);
        correction.SupersedesProposalId.Should().BeNull();

        var store = Substitute.For<ICorporateActionOperationsStore>();
        store.RecordSourceProposalAsync(Arg.Any<CorporateActionSourceProposalDto>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<CorporateActionSourceProposalDto>());
        var proposal = await new CorporateActionOperationsService(store).RecordSourceProposalAsync(correction);

        proposal.State.Should().Be(CorporateActionSourceProposalStates.ReviewRequired);
        proposal.ActionAvailability!.CanAccept.Should().BeFalse();
        proposal.AcceptedCorporateActionId.Should().BeNull();
        proposal.InitialCaseId.Should().BeNull();
    }

    [Fact]
    public async Task FinnhubDividend_RecordDateBeforeExDate_StagesForReview()
    {
        const string row = """{"symbol":"ACME","date":"2024-01-03","recordDate":"2024-01-02","payDate":"2024-01-17","amount":5,"currency":"USD"}""";

        var request = await StageFinnhubAsync(Guid.NewGuid(), row);

        request.ProposedAction.RecordDate.Should().Be(new DateOnly(2024, 1, 2));
        request.ProposedAction.ExDate.Should().Be(new DateOnly(2024, 1, 3));
        request.ProviderIdentity.ReleaseStatus.Should().Be(CorporateActionProviderReleaseStatusDto.ReviewOnly);
    }

    [Fact]
    public async Task FinnhubDividend_PaymentBeforeExDate_StagesForReview()
    {
        const string row = """{"symbol":"ACME","date":"2024-01-04","recordDate":"2024-01-02","payDate":"2024-01-03","amount":5,"currency":"USD"}""";

        var request = await StageFinnhubAsync(Guid.NewGuid(), row);

        request.ProposedAction.PayDate.Should().Be(new DateOnly(2024, 1, 3));
        request.ProposedAction.ExDate.Should().Be(new DateOnly(2024, 1, 4));
        request.ProviderIdentity.ReleaseStatus.Should().Be(CorporateActionProviderReleaseStatusDto.ReviewOnly);
    }

    [Fact]
    public async Task FinnhubWrongSecurity_WithholdsValidCompanionFamilyFromDurableIngest()
    {
        using var handler = new StubHttpMessageHandler(request => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.AbsolutePath.EndsWith("/split", StringComparison.Ordinal)
                ? """[{"symbol":"OTHER","date":"2024-01-02","fromFactor":1,"toFactor":2}]"""
                : """[{"symbol":"ACME","date":"2024-01-02","amount":0.375}]""")
        });
        var orchestrator = CreateDurableOrchestrator(Guid.NewGuid(), out var recorded,
            FinnhubCorporateActionProviderTests.CreateSut(handler));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest(MinimumSourcesToApply: 1));

        recorded.Should().BeEmpty();
        result.Applied.Should().Be(0);
        result.Staged.Should().Be(0);
        result.Errors.Should().ContainSingle().Which.Should().Contain("splits:symbol-mismatch");
    }

    private static async Task<RecordCorporateActionSourceProposalRequestDto> StageFinnhubAsync(Guid id, string row)
    {
        using var handler = new StubHttpMessageHandler(request => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.AbsolutePath.EndsWith("/split", StringComparison.Ordinal)
                ? "[]" : $"[{row}]")
        });
        var orchestrator = CreateDurableOrchestrator(id, out var recorded,
            FinnhubCorporateActionProviderTests.CreateSut(handler));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest(MinimumSourcesToApply: 1));

        result.Errors.Should().BeEmpty();
        result.Applied.Should().Be(0);
        result.Staged.Should().Be(1);
        result.Proposals.Should().ContainSingle().Which.AutoApplied.Should().BeFalse();
        return recorded.Should().ContainSingle().Which;
    }

    [Fact]
    public async Task IngestAsync_TypedMergerPreservesTermsAndRawEvidenceWithoutInferringCurrencyOrAcceptance()
    {
        var securityId = Guid.NewGuid();
        const string raw = """{ "id": "native-merger", "cash_rate": 5, "acquirer_symbol": "SUCCESSOR" }""";
        var evidence = new CorporateActionRetainedSourceEvidenceDto(
            "stock_and_cash_merger", "alpaca-market-data-corporate-actions-v1/meridian-v2", raw,
            Sha256Digest.ComputeUtf8(raw));
        var command = Dividend(securityId, "alpaca", 5m) with
        {
            ActionType = CorporateActionEventTypes.MergerAbsorption,
            Currency = null,
            PreserveUnknownCurrency = true,
            ExchangeRatio = 0.5m,
            Payload = JsonSerializer.SerializeToElement(new
            {
                cashConsiderationPerUnit = 5m,
                acquirerSymbol = "SUCCESSOR",
                providerEventType = "stock_and_cash_merger",
            }),
            SourceEventId = "native-merger",
            SourceEventVersion = "payload-sha256:fixture:alpaca-rest-v2",
            SourceEvidence = evidence,
        };
        var orchestrator = CreateDurableOrchestrator(securityId, out var recorded,
            new StubProvider("alpaca", command));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest(MinimumSourcesToApply: 1));

        result.Errors.Should().BeEmpty();
        result.Applied.Should().Be(0);
        var request = recorded.Should().ContainSingle().Subject;
        request.ProviderIdentity.SourceEventId.Should().Be("native-merger");
        request.ProviderIdentity.ReleaseStatus.Should().Be(CorporateActionProviderReleaseStatusDto.ReviewOnly);
        request.ProposedAction.Currency.Should().BeNull();
        request.ProposedAction.ExchangeRatio.Should().Be(0.5m);
        request.ProposedAction.AcquirerSecurityId.Should().BeNull("a provider ticker cannot invent a mastered successor ID");
        request.ProposedAction.Payload!.Value.GetProperty("cashConsiderationPerUnit").GetDecimal().Should().Be(5m);
        request.ProposedAction.SourceEvidence.Should().Be(evidence);
        result.Proposals.Should().ContainSingle().Which.AutoApplied.Should().BeFalse();
    }

    [Fact]
    public async Task IngestAsync_SpinoffDistributionRatioAndSuccessorDisagreementRemainDistinct()
    {
        var securityId = Guid.NewGuid();
        var first = Dividend(securityId, "provider-a", 0m) with
        {
            ActionType = CorporateActionEventTypes.SpinOff,
            Amount = null,
            Currency = null,
            DistributionRatio = 0.25m,
            Payload = JsonSerializer.SerializeToElement(new { newSymbol = "CHILD-A" }),
            SourceEventId = "spin-a",
            SourceEventVersion = "v1",
        };
        var second = first with
        {
            SourceProvider = "provider-b",
            SourceEventId = "spin-b",
            DistributionRatio = 0.5m,
            Payload = JsonSerializer.SerializeToElement(new { newSymbol = "CHILD-B" }),
        };
        var orchestrator = CreateDurableOrchestrator(securityId, out var recorded,
            new StubProvider("provider-a", first), new StubProvider("provider-b", second));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        result.Errors.Should().BeEmpty();
        recorded.Should().HaveCount(2);
        recorded.Select(request => request.ProposedAction.DistributionRatio).Should().BeEquivalentTo(new decimal?[] { 0.25m, 0.5m });
        recorded.Select(request => request.ClaimedEconomicFingerprint).Should().OnlyHaveUniqueItems();
        recorded.Should().OnlyContain(request => request.DisplayMetadata!.DissentingSources.Count == 1);
        recorded[0].DisplayMetadata!.DissentingFields!.Select(field => field.Field)
            .Should().Contain(nameof(CorporateActionDto.DistributionRatio)).And.Contain(nameof(CorporateActionDto.Payload));
    }
}
