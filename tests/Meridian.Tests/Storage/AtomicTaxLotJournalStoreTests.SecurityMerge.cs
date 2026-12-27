using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Ledger;
using Meridian.Tests.AssetOperations;
using Meridian.Contracts.Workstation;
using NSubstitute;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Storage.SecurityMaster;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Storage;

internal sealed partial class LedgerPostgresTestDatabase
{
    public async Task<SecurityMasterOptions> CreateEventedMasterAsync()
    {
        var options = LedgerTestTemplate.SecurityOptions(Options.ConnectionString, CreateSchemaName("lot_master"));
        await SecurityMasterTestCapabilityFloor.InitializeAndActivateAsync(_server, options);
        return options;
    }
}

public sealed partial class AtomicTaxLotJournalStoreTests
{
    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task RetiredPool_PaydownRequiresTheReviewedRetirementVersion()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true, factorPool: true);
        var stale = await FactorPaydownCommandAsync(fixture, 0.90m, FirstPaydown);
        await fixture.RetireSourceAsync();
        var attempt = () => fixture.Store.AppendAssetPostingAsync(stale);
        await attempt.Should().ThrowAsync<LedgerValidationException>().WithMessage("*Security Master*");
        var command = await FactorPaydownCommandAsync(fixture, 0.90m, FirstPaydown);
        var result = await fixture.Store.AppendAssetPostingAsync(command);
        result.MutatedLots.Single().CurrentFactor.Should().Be(0.90m);
        (await fixture.Restart().AppendAssetPostingAsync(command)).IsExactReplay.Should().BeTrue();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task RetiredSecurity_CapitalReturnCanReduceExistingBasisOnce()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true);
        var stale = await CapitalReturnCommandAsync(fixture);
        await fixture.RetireSourceAsync();
        var attempt = () => fixture.Store.AppendAssetPostingAsync(stale);
        await attempt.Should().ThrowAsync<LedgerValidationException>().WithMessage("*Security Master*");
        var command = await CapitalReturnCommandAsync(fixture);
        var result = await fixture.Store.AppendAssetPostingAsync(command);
        var lot = result.MutatedLots.Single();
        lot.ToOpenLot().OpenTransactionCostBasis.Should().Be(6550m);
        lot.OpenQuantity.Should().Be(fixture.Lot.OpenQuantity);
        (await fixture.Restart().AppendAssetPostingAsync(command)).IsExactReplay.Should().BeTrue();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task RetiredPredecessor_CanDeliverAnActiveSuccessorButCannotReceiveASplitLot()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true, accountingBasis: AccountingBasisKindDto.Gaap);
        var original = await AcquireSplitAncestryUnitsAsync(fixture);
        var stale = await SuccessorCommandAsync(fixture, advanceRefunding: false);
        await fixture.RetireSourceAsync();
        var attempt = () => fixture.Store.AppendAssetPostingAsync(stale);
        await attempt.Should().ThrowAsync<LedgerValidationException>().WithMessage("*Security Master*");
        var split = await SplitAncestryCommandAsync(fixture, original, Guid.NewGuid(),
            OpenLotSuccessorTestData.EffectiveDate, 2m, false);
        var sameIdentity = () => fixture.Store.AppendAssetPostingAsync(split);
        await sameIdentity.Should().ThrowAsync<LedgerValidationException>().WithMessage("*Security Master*");
        var command = await SuccessorCommandAsync(fixture, advanceRefunding: false);
        var result = await fixture.Store.AppendAssetPostingAsync(command);
        result.MutatedLots.Single(lot => lot.SecurityId == fixture.Security.SecurityId).OpenQuantity.Should().Be(0m);
        result.MutatedLots.Single(lot => lot.SecurityId != fixture.Security.SecurityId).OpenQuantity.Should().BePositive();
        (await fixture.Restart().AppendAssetPostingAsync(command)).IsExactReplay.Should().BeTrue();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task RestoringTheSameIdentityCannotAuthorizeAPurchaseDuringTheRetiredInterval()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var (purchase, authority) = await PrepareReferencePostingAsync(database, disposal: false);
        var options = await database.CreateEventedMasterAsync();
        var events = new PostgresSecurityMasterEventStore(options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var snapshots = new PostgresSecurityMasterSnapshotStore(options);
        var securities = new PostgresSecurityMasterStore(options);
        var revisions = Substitute.For<ISecurityMasterRevisionStore>();
        using var service = new SecurityMasterService(events, snapshots, securities, new SecurityMasterAggregateRebuilder(events, snapshots),
            options, NullLogger<SecurityMasterService>.Instance, revisionStore: revisions);
        var date = purchase.Journal.Entry.Timestamp;
        var start = date.AddYears(-1);
        await service.CreateAsync(new(TestSecurityId, "Equity",
            JsonSerializer.SerializeToElement(new { displayName = "Restore", currency = "USD", countryOfRisk = "US", issuerName = "Issuer", exchange = "XNAS", lotSize = 1, tickSize = 0.01m }),
            JsonSerializer.SerializeToElement(new { shareClass = "Common" }),
            [new(SecurityIdentifierKind.Ticker, "RST", true, start)], start, "test", "feed", null, "create"));
        await service.DeactivateAsync(new(TestSecurityId, 1, date.AddDays(-5), "test", "operator", null, "delisted"));
        var proposal = new SecurityLifecycleProposal(TestSecurityId, 2, "Restore", "listing reinstated", Actor: "maker");
        var revisionId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var revision = new SecurityMasterRevisionRecord(revisionId, TestSecurityId, SecurityMasterRevisionStateDto.Approved,
            "checker", now, now, WorkflowId: Guid.NewGuid(), FieldPath: "security.lifecycle", FieldValue: JsonSerializer.Serialize(proposal),
            FieldValueRecorded: true)
        { DraftedBy = "maker", SubmittedBy = "maker" };
        revisions.GetAsync(revisionId, Arg.Any<CancellationToken>()).Returns(revision);
        var handler = new ApprovedSecurityLifecycleHandler(revisions, service, securities, new PostgresSecurityMasterRedirectStore(options));
        await handler.HandleAsync(new(TestSecurityId, revisionId, 2, now, ["security.lifecycle"], null!, [], "publisher", null));
        var restored = (await securities.GetProjectionAsync(TestSecurityId))!;
        restored.Status.Should().Be(SecurityStatusDto.Active);
        var history = await events.LoadAsync(TestSecurityId);
        SecurityRetirementHistory.WasRetiredAtAcquisition(history, TestSecurityId, restored.Version,
            DateOnly.FromDateTime(date.UtcDateTime), date).Should().BeTrue();
        SecurityRetirementHistory.WasRetiredAtAcquisition(history, TestSecurityId, restored.Version,
            DateOnly.FromDateTime(now.UtcDateTime), now).Should().BeFalse();
        var ledger = new PostgresLedgerJournalStore(database.Options, backfillSecurityMaster: () => securities,
            backfillPositions: () => authority.Positions, postingAuthorities: LedgerPostgresTestDatabase.SyntheticFinancialPostingAuthorities);
        purchase = (purchase with { ReferenceVersions = new(restored.Version, authority.Position.Version) }).WithComputedFingerprint();
        var buy = () => ledger.AppendAssetPostingAsync(purchase);
        await buy.Should().ThrowAsync<LedgerValidationException>().WithMessage("*retirement interval*");
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task BuyMergeSell_RetainsTheOriginalLotBasisAndCannotBuyMoreUnderTheRetiredId()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var (purchase, authority) = await PrepareReferencePostingAsync(database, disposal: false);
        var options = await database.CreateEventedMasterAsync();
        var events = new PostgresSecurityMasterEventStore(options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var snapshots = new PostgresSecurityMasterSnapshotStore(options);
        var securities = new PostgresSecurityMasterStore(options);
        var service = new SecurityMasterService(events, snapshots, securities, new SecurityMasterAggregateRebuilder(events, snapshots),
            options, NullLogger<SecurityMasterService>.Instance);
        var redirects = new PostgresSecurityMasterRedirectStore(options);
        var merges = new SecurityMasterMergeService(service, securities, redirects, NullLogger<SecurityMasterMergeService>.Instance);
        PostgresLedgerJournalStore OpenLedger() => new(database.Options, backfillSecurityMaster: () => securities,
            backfillPositions: () => authority.Positions, postingAuthorities: LedgerPostgresTestDatabase.SyntheticFinancialPostingAuthorities);

        var survivor = Guid.NewGuid();
        var start = DateTimeOffset.Parse("2020-01-01T00:00:00Z");
        foreach (var (id, ticker) in new[] { (TestSecurityId, "OLD"), (survivor, "NEW") })
        {
            await service.CreateAsync(new(id, "Equity",
                JsonSerializer.SerializeToElement(new { displayName = ticker, currency = "USD", countryOfRisk = "US", issuerName = "Issuer", exchange = "XNAS", lotSize = 1, tickSize = 0.01m }),
                JsonSerializer.SerializeToElement(new { shareClass = "Common" }),
                [new(SecurityIdentifierKind.Ticker, ticker, true, start)], start, "test", "feed", null, "create"));
        }

        var ledger = OpenLedger();
        var lot = (await ledger.AppendAssetPostingAsync(purchase)).MutatedLots.Single();
        lot.OpenQuantity.Should().Be(100m);
        await ledger.SaveTaxLotPolicyAsync(new(Guid.NewGuid(), purchase.LedgerBookId, lot.Account,
            LedgerTaxLotReliefMethod.Fifo, "reference-fifo", lot.AcquiredDate, lot.CreatedAt, lot.CreatedAt));
        await merges.MergeAsync(new(TestSecurityId, survivor, 1, "operator", "Duplicate listing"));
        (await redirects.GetAsync(TestSecurityId))!.SurvivorSecurityId.Should().Be(survivor);
        var retired = (await securities.GetProjectionAsync(TestSecurityId))!;
        retired.Status.Should().Be(SecurityStatusDto.Inactive);
        var versions = new AtomicLotReferenceVersions(retired.Version, authority.Position.Version);
        var more = (BuildAcquisitionCommand(purchase.LedgerBookId, purchase.Journal.PeriodId,
            purchase.ExpectedPeriodVersion, "buy-after-retirement") with
        { ReferenceVersions = versions }).WithComputedFingerprint();
        var buyMore = () => ledger.AppendAssetPostingAsync(more);
        await buyMore.Should().ThrowAsync<LedgerValidationException>().WithMessage("*reference authority*");

        var eventId = Guid.NewGuid();
        var journal = BuildJournalWrite(purchase.LedgerBookId, purchase.Journal.PeriodId, eventId,
            "sell-after-merge", "Cash", "Investment lots", 10_000m);
        var evidence = BuildEvidence("sell-after-merge", 'd');
        var sale = AtomicTaxLotJournalCommand.Create(Guid.NewGuid(), purchase.LedgerBookId, journal, eventId,
            "sell-after-merge", purchase.ExpectedPeriodVersion, AtomicTaxLotMutationKind.Disposal, [evidence],
            disposalSelections: [new(lot.TaxLotRecordId, lot.LotId, lot.Version, 100m, 100m, 0, evidence.EvidenceId, 100m, 10_000m)],
            reliefMethod: "Fifo", policyRevision: "reference-fifo", referenceVersions: versions);
        var posted = await ledger.AppendAssetPostingAsync(sale);
        posted.IsExactReplay.Should().BeFalse();
        var relieved = posted.Mutations.Single();
        relieved.CostBasis.Should().Be(10_000m);
        relieved.LotAfter.OpenQuantity.Should().Be(0m);
        relieved.LotAfter.SecurityId.Should().Be(TestSecurityId);
        relieved.LotAfter.TaxLotRecordId.Should().Be(lot.TaxLotRecordId);
        var replay = await OpenLedger().AppendAssetPostingAsync(sale);
        replay.IsExactReplay.Should().BeTrue();
        replay.Mutations.Single().MutationRecordId.Should().Be(relieved.MutationRecordId);
    }
}
