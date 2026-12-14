using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Instruments.AssetOperations;
using Meridian.ReferenceData.CorporateActions;
using Meridian.Tests.Infrastructure.Providers.Simulation;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class AlpacaCorporateActionProviderTests
{
    [Fact]
    public async Task WireMock_RedemptionObservation_ReviewedTermsProduceCashAndPositionProjectionWithoutPosting()
    {
        const string body = """
            {"corporate_actions":{"redemptions":[{"id":"synthetic-redemption","symbol":"ZZSYN-BOND",
            "rate":100,"payable_date":"2026-08-25","process_date":"2026-08-24"}]},"next_page_token":null}
            """;
        using var sim = new ProviderSimulation(new("alpaca-redemption-projection", 1, "data.alpaca.markets", [
            new("GET", "/v1/corporate-actions", 200, body, "symbols", "ZZSYN-BOND")
        ], ClockUtc: new DateTimeOffset(2026, 8, 25, 12, 0, 0, TimeSpan.Zero)));
        using var handler = sim.CreateHandler();
        var provider = CreateSut(handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var security = Guid.Parse("00000000-0000-0000-0000-000000000711");
        var response = await provider.FetchWithOutcomeAsync("ZZSYN-BOND", security, deadline.Token);
        response.IsComplete.Should().BeTrue();
        var observation = response.Observations.Should().ContainSingle().Subject;
        observation.ActionType.Should().Be("SecurityRedemption");
        observation.ReleaseStatus.Should().Be(CorporateActionProviderReleaseStatusDto.ReviewOnly);
        observation.Currency.Should().BeNull("the provider did not establish denomination");
        observation.Amount.Should().BeNull("a redemption rate must not turn into dividend income");
        var rate = observation.Payload!.Value.GetProperty("redemptionRate").GetDecimal();
        rate.Should().Be(100m);

        // The isolated reviewed contract explicitly supplies USD, 100 face, and a 98 USD book
        // basis. The provider observation supplies source evidence, never approval or posting authority.
        var source = Guid.Parse("00000000-0000-0000-0000-000000000712");
        var position = Guid.Parse("00000000-0000-0000-0000-000000000713");
        var positionSnapshot = Guid.Parse("00000000-0000-0000-0000-000000000714");
        var lots = Guid.Parse("00000000-0000-0000-0000-000000000715");
        var policy = Guid.Parse("00000000-0000-0000-0000-000000000716");
        var request = new CorporateActionAccountingProjectionRequest(source, 1,
            CorporateActionAccountingTypeDto.CallRedemption, AccountingBasisKindDto.Gaap,
            security, position, 1, 1, new DateOnly(2026, 8, 25), new DateOnly(2026, 8, 25),
            new DateTimeOffset(2026, 8, 25, 12, 0, 0, TimeSpan.Zero), "USD", "SyntheticReview",
            observation.SourceEventId!, observation.EvidenceHash!,
            new CorporateActionEconomicsDto(AffectedQuantity: 100m, CarryingAmount: 98m, ParAmount: 100m,
                GrossCashConsideration: rate),
            EvidenceManifest: [
                new(CorporateActionProjectionEvidenceRoleDto.SourceEvent, "source", observation.EvidenceReference!,
                    observation.EvidenceHash!, 1, "SecurityMasterCorporateAction", source.ToString("D")),
                new(CorporateActionProjectionEvidenceRoleDto.PositionSnapshot, "position", "evidence://synthetic/position",
                    new string('b', 64), 1, "PositionSnapshot", positionSnapshot.ToString("D")),
                new(CorporateActionProjectionEvidenceRoleDto.LotSnapshot, "lots", "evidence://synthetic/lots",
                    new string('c', 64), 1, "LotSnapshot", lots.ToString("D")),
                new(CorporateActionProjectionEvidenceRoleDto.PolicyDecision, "policy", "evidence://synthetic/policy",
                    new string('d', 64), 1, "CorporateActionPolicyDecision", policy.ToString("D"))
            ], CaseId: Guid.Parse("00000000-0000-0000-0000-000000000717"), CaseVersion: 1,
            PolicyDecisionVersion: 1, PositionSnapshotId: positionSnapshot,
            AccountingScope: new("synthetic-tenant", "synthetic-company", "synthetic-fund",
                Guid.Parse("00000000-0000-0000-0000-000000000718"),
                Guid.Parse("00000000-0000-0000-0000-000000000719"), 1, "US"),
            LotSnapshotId: lots, LotSnapshotVersion: 1, PolicyDecisionId: policy);
        var projection = new CorporateActionAccountingProjectionService(ClearwaterCorporateActionRuleProfileV1.Instance)
            .Project(request);
        projection.Blockers.Should().BeEmpty();
        projection.Status.Should().Be(CorporateActionProjectionStatusDto.Projected);
        projection.PostingSet!.Components.Should().Contain(component =>
            component.Kind == CorporateActionPostingComponentKindDto.Cash && component.Amount == 100m && component.Currency == "USD");
        projection.PostingSet.Components.Should().Contain(component =>
            component.Kind == CorporateActionPostingComponentKindDto.CarryingValueRelief && component.Amount == 98m);
        projection.PostingSet.Components.Should().Contain(component =>
            component.Kind == CorporateActionPostingComponentKindDto.RealizedGain && component.Amount == 2m);
        projection.LotMutations.Should().NotBeNull();
        projection.LotMutations!.Mutations.Should().ContainSingle().Which.Quantity.Should().Be(100m);
        projection.EvidenceManifest.Should().Contain(e => e.ContentHashSha256 == observation.EvidenceHash);
        OfflineProviderCertification.Check(sim.ScenarioId, sim, true).Outcome.Should().Be(CertificationOutcome.Passed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WireMock_RealCorporateActionProvider_PagesOrWithholdsIncompleteHistory(bool interrupted)
    {
        const string first = """{"corporate_actions":{"cash_dividends":[{"id":"synthetic-dividend","symbol":"ZZSYN1","rate":0.25,"process_date":"2026-03-02","ex_date":"2026-03-02"}]},"next_page_token":"next"}""";
        const string second = """{"corporate_actions":{"forward_splits":[{"id":"synthetic-split","symbol":"ZZSYN1","old_rate":1,"new_rate":2,"process_date":"2026-03-03","ex_date":"2026-03-03"}]},"next_page_token":null}""";
        using var sim = new ProviderSimulation(new("corporate-actions-" + interrupted, 1, "data.alpaca.markets", [
            new("GET", "/v1/corporate-actions", 200, first, "symbols", "ZZSYN1"),
            new("GET", "/v1/corporate-actions", interrupted ? 503 : 200, interrupted ? "{}" : second, "page_token", "next")
        ], ClockUtc: new DateTimeOffset(2026, 3, 3, 15, 30, 0, TimeSpan.Zero)));
        using var handler = sim.CreateHandler();
        var provider = CreateSut(handler);
        var security = Guid.Parse("00000000-0000-0000-0000-000000000421");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var result = await provider.FetchWithOutcomeAsync("ZZSYN1", security, deadline.Token);
        if (interrupted)
        {
            result.Status.Should().Be(CorporateActionFetchStatus.Incomplete);
            result.Observations.Should().BeEmpty();
            result.WithheldObservationCount.Should().Be(1);
        }
        else
        {
            result.IsComplete.Should().BeTrue();
            result.Observations.Select(x => x.SourceEventId).Should().Equal("synthetic-dividend", "synthetic-split");
            result.Observations[0].Amount.Should().Be(0.25m);
            result.Observations[1].SplitToFactor.Should().Be(2m);
            result.Observations.Should().OnlyContain(x => x.SecurityId == security
                && x.ReleaseStatus == CorporateActionProviderReleaseStatusDto.ReviewOnly && x.EvidenceHash != null);
        }
        OfflineProviderCertification.Check(sim.ScenarioId, sim, true).Outcome.Should().Be(CertificationOutcome.Passed);
    }
}
