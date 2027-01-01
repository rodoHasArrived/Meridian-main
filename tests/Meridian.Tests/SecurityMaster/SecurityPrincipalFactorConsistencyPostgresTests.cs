using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Storage.SecurityMaster;
using Meridian.Strategies.Services;
using Meridian.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using static Meridian.Tests.SecurityMaster.PrincipalFactorScenario;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Integration")]
public sealed class SecurityPrincipalFactorConsistencyPostgresTests(SecurityMasterDatabaseFixture fixture)
    : IClassFixture<SecurityMasterDatabaseFixture>
{
    [SecurityMasterDatabaseFact]
    public async Task ReopeningAfterRestatement_PreservesTermsAndBothRecordedBalances()
    {
        using var directory = TestArtifactDirectory.Create(nameof(ReopeningAfterRestatement_PreservesTermsAndBothRecordedBalances));
        var options = fixture.Options;
        var events = new PostgresSecurityMasterEventStore(options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var snapshots = new PostgresSecurityMasterSnapshotStore(options);
        var store = new PostgresSecurityMasterStore(options);
        using var writer = new SecurityMasterService(events, snapshots, store, new SecurityMasterAggregateRebuilder(events, snapshots),
            options, NullLogger<SecurityMasterService>.Instance);
        var id = Guid.NewGuid();
        var issue = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await writer.CreateAsync(new CreateSecurityRequest(id, "StructuredCredit", Bond().CommonTerms,
            JsonSerializer.SerializeToElement(new
            {
                tranche = "A",
                collateralType = "Mortgages",
                originalFace = 1_000_000m,
                couponOrIndex = "6",
                rateUnit = "Percent",
                issueDate = "2026-01-01",
                maturity = "2027-01-01",
                paymentFrequency = "Monthly",
                dayCount = "30/360",
                factorSchedule = "evidence://trustee/schedule",
                factorScheduleEntries = Bond().AssetSpecificTerms.GetProperty("factorScheduleEntries")
            }), [new SecurityIdentifierDto(SecurityIdentifierKind.InternalCode, $"POOL-{id:N}", true, issue)],
            issue, "synthetic", "trustee", null, "create pool"));
        var cases = new PostgresSecurityMasterExceptionCaseStore(options);
        var observations = new SecurityFactorObservationService(new PostgresSecurityFactorObservationStore(options), cases);
        var first = await observations.RecordAsync(id, October, 0.874m, "trustee", "evidence://october", "ops");
        await new PostgresSecurityMasterCashFlowStore(options).UpsertSourceAsync(
            Source() with { SecurityId = id, LastUpdatedUtc = first.Observation.RecordedAt });
        var before = await CheckBalance(first.Observation.RecordedAt, 874_000m);
        var correction = await observations.RecordAsync(id, October, 0.861m, "trustee", "evidence://revised", "ops");

        correction.PriorObservationId.Should().Be(first.Observation.ObservationId);
        var after = await CheckBalance(correction.Observation.RecordedAt, 861_000m);
        after.ContentSha256.Should().NotBe(before.ContentSha256);
        var reopened = Open(correction.Observation.RecordedAt);
        var historical = await reopened.CaptureProjectionAsync(id, StructuredCashFlowScenario.Base, before.Context);
        historical!.ContentSha256.Should().Be(before.ContentSha256);
        var replay = await reopened.ReplayProjectionAsync(before.ContentSha256);
        replay!.Schedule.Should().BeEquivalentTo(before.Projection.Schedule, options => options.WithStrictOrdering());
        (await events.LoadAsync(id)).Should().ContainSingle().Which.StreamVersion.Should().Be(1);
        (await cases.ListAsync(SecurityMasterExceptionCaseStatus.Open)).Should().ContainSingle(c =>
            c.SecurityId == id && c.Category == SecurityFactorObservationService.FactorRestatementCategory);

        // A published October balance and an open review case do not turn September's
        // last contractual factor into authority for an October accounting event.
        var adapter = new SecurityMasterAccountingEventSourceAdapter(Query(events), validTime: new SecurityMasterValidTimeQuery(events));
        var request = await adapter.BuildRequestAsync(OctoberRun(id), new ReconciliationRunRequest("pool-close"));
        request!.FactorSchedule.Should().ContainSingle().Which.CurrentFactor.Should().Be(0.95m);
        var result = new SecurityMasterAccountingEventService().Generate(request);
        result.Issues.Should().Contain(issue => issue.Code == "FACTOR_STALE");
        result.ExpectedEvents.Should().NotContain(item => item.EventKind == ExpectedAccountingEventKindDto.RecognizePrincipalPaydown);

        SecurityMasterQueryService Query(PostgresSecurityMasterEventStore history)
            => new(history, new PostgresSecurityMasterStore(options),
                new SecurityMasterAggregateRebuilder(history, new PostgresSecurityMasterSnapshotStore(options)));

        SecurityMasterCashFlowService Open(DateTimeOffset knownAt)
        {
            var history = new PostgresSecurityMasterEventStore(options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
            return new SecurityMasterCashFlowService(null, new PostgresSecurityMasterCashFlowStore(options), [], Query(history),
                NullLogger<SecurityMasterCashFlowService>.Instance, receiptStore: new FileSecurityCashFlowReceiptStore(directory.RootPath),
                clock: new FakeTimeProvider(knownAt), validTime: new SecurityMasterValidTimeQuery(history),
                factorObservations: new PostgresSecurityFactorObservationStore(options));
        }

        async Task<SecurityCashFlowCalculationReceipt> CheckBalance(DateTimeOffset cutoff, decimal expected)
        {
            var service = Open(cutoff);
            var captured = await service.CaptureProjectionAsync(id, StructuredCashFlowScenario.Base,
                new BondCalculationContext(AsOf, KnownAt: cutoff, SecurityVersion: 1));
            captured!.Projection.BlockedReason.Should().BeNull();
            captured.Projection.Schedule.Last().PrincipalAmount.Should().Be(expected);
            var live = await service.GetProjectionAsOfAsync(id, StructuredCashFlowScenario.Base, AsOf);
            live!.BlockedReason.Should().BeNull();
            live.Schedule.Last().PrincipalAmount.Should().Be(expected);
            return captured;
        }
    }

    private static StrategyRunDetail OctoberRun(Guid id)
    {
        var end = KnownNovember1.AddDays(-1);
        var summary = new StrategyRunSummary("pool-close", "synthetic", "Synthetic", default, default, default,
            AsOf, end, null, null, "synthetic", null, null, null, null, 0, end);
        var portfolio = new PortfolioSummary("synthetic", "pool-close", end, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, [])
        {
            AccountingPositions = [new StrategyPositionAccountingEvidence("POOL", "synthetic", id, IsShort: false,
                Quantity: 950_000m, MonetaryBasis: 950_000m, QuantityUnit: nameof(SecurityLotUnitKind.FaceValue),
                Multiplier: 1m, Currency: "USD")]
        };
        return new StrategyRunDetail(summary, new Dictionary<string, string>(), portfolio, null);
    }
}
