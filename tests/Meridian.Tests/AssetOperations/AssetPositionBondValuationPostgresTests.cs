using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Valuation;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Serialization;
using Meridian.Ledger;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
using Meridian.Storage.SecurityMaster;
using Meridian.TestSupport;
using Meridian.Tests.SecurityMaster;
using Meridian.Tests.Storage;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.AssetOperations;

/// <summary>Real PostgreSQL boundaries for historical security terms, position scope, price receipts and posted balances.</summary>
[Trait("Category", "Integration")]
public sealed partial class AssetPositionBondValuationPostgresTests
{
    [LedgerDatabaseFact]
    public async Task ValueAsync_RetainedPriceAndPostedBalances_ReplayExactlyAfterRestartAndLaterCorrection()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        using var fixture = new AssetBondValuationFixture();
        await using var database = await BondDatabase.CreateAsync(fixture, ct);
        foreach (var journal in fixture.Journals)
            await database.SeedHistoricalJournalAsync(journal, ct);
        var originalRequest = fixture.Request;

        var original = await database.CreateValuationService().ValueAsync(originalRequest, fixture.Book, ct);

        original.Status.Should().Be("Ready", string.Join("; ", original.Blockers.Select(item => item.Reason)));
        original.BondExplanation!.CleanMarketValue.Should().Be(980_000m);
        original.BondExplanation.SettlementAccruedInterest.Should().Be(15_000m);
        original.BondExplanation.DirtyMarketValue.Should().Be(995_000m);
        original.BondExplanation.PrincipalCarryingAmount.Should().Be(970_000m);
        original.BondExplanation.AccruedInterestCarryingAmount.Should().Be(15_000m);
        original.BondExplanation.ComparableCarryingValue.Should().Be(985_000m);
        original.BondExplanation.MarketOverBookDifference.Should().Be(10_000m);
        original.BondExplanation.AccountingContributions.Should().HaveCount(2);
        original.BondExplanation.AccountingContributions.Should().OnlyContain(line => line.GlobalSequence > 0);

        // A corrected observation is a new immutable observation, never a replacement of the old receipt.
        await database.Prices.RecordRawPriceAsync(database.Observation with
        { Price = 99m, PriceAsOf = database.Observation.PriceAsOf.AddHours(1) }, ct);
        var correctedSelection = await database.Pricing.GetGoldenCopyPriceAsOfAsync(
            AssetBondValuationFixture.SecurityId, AssetBondValuationFixture.AccountId, fixture.AsOf, ct);
        var correctedRequest = originalRequest with { SelectionReceiptId = correctedSelection!.SelectionReceiptId };
        var corrected = await database.CreateValuationService().ValueAsync(correctedRequest, fixture.Book, ct);
        corrected.BondExplanation!.CleanMarketValue.Should().Be(990_000m);
        corrected.BondExplanation.DirtyMarketValue.Should().Be(1_005_000m);
        corrected.UnrealizedPnl.Should().Be(20_000m);
        corrected.CalculationId.Should().NotBe(original.CalculationId);

        database.RestartServices();
        var reopenedPrice = await database.Pricing.GetGoldenCopySelectionAsync(
            AssetBondValuationFixture.SecurityId, AssetBondValuationFixture.AccountId,
            original.SelectionReceiptId!.Value, ct);
        reopenedPrice!.GoldenCopyPrice.Should().Be(98m);
        reopenedPrice.Quotation.Should().Be(database.Observation.Quotation);
        var replayed = await database.CreateValuationService().ValueAsync(originalRequest, fixture.Book, ct);
        replayed.UnrealizedPnl.Should().Be(10_000m);
        replayed.SelectionReceiptId.Should().Be(original.SelectionReceiptId);
        replayed.CalculationId.Should().Be(original.CalculationId);
        JsonElement.DeepEquals(JsonSerializer.SerializeToElement(replayed),
            JsonSerializer.SerializeToElement(original)).Should().BeTrue();
        (await database.Ledger.QueryAsync(new(LedgerBookId: AssetBondValuationFixture.BookId), ct))
            .Should().HaveCount(2, "read-only valuation and price correction do not post accounting entries");
    }

    [LedgerDatabaseFact]
    public async Task ValueAsync_PostgresEffectiveCutoffAndPositionScope_DistinguishMissingFromOffsettingZero()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        using var fixture = new AssetBondValuationFixture(new(2026, 1, 1));
        await using var database = await BondDatabase.CreateAsync(fixture, ct);
        await database.SeedHistoricalJournalAsync(fixture.Journals[0], ct);
        await database.SeedHistoricalJournalAsync(fixture.CreateJournal(10, LedgerAccounts.AccruedInterestReceivableAccountName,
            15_000m, effectiveDate: new(2026, 1, 2)), ct);
        await database.SeedHistoricalJournalAsync(fixture.CreateJournal(11, LedgerAccounts.AccruedInterestReceivableAccountName,
            15_000m, positionId: Guid.Parse("60000000-0000-0000-0000-000000000099")), ct);

        var missing = await database.CreateValuationService().ValueAsync(fixture.Request, fixture.Book, ct);

        missing.MarketValue.Should().Be(980_000m, "settlement is a coupon date with no market accrued interest");
        missing.BondExplanation!.AccruedInterestCarryingAmount.Should().BeNull();
        missing.BondExplanation.ComparableCarryingValue.Should().BeNull();
        missing.UnrealizedPnl.Should().BeNull("neither a future balance nor another position supplies missing evidence");
        missing.BondExplanation.AccountingContributions.Should().ContainSingle();

        await database.SeedHistoricalJournalAsync(fixture.Journals[1], ct);
        await database.SeedHistoricalJournalAsync(fixture.CreateJournal(3, LedgerAccounts.AccruedInterestReceivableAccountName, -15_000m), ct);
        database.RestartServices();
        var measuredZero = await database.CreateValuationService().ValueAsync(fixture.Request, fixture.Book, ct);
        measuredZero.BondExplanation!.AccruedInterestCarryingAmount.Should().Be(0m);
        measuredZero.BondExplanation.ComparableCarryingValue.Should().BeNull();
        measuredZero.UnrealizedPnl.Should().BeNull("offsetting legacy observations do not supply compatible current-period posting proof");
        measuredZero.BondExplanation.AccountingContributions.Should().HaveCount(3);
    }

    private sealed partial class BondDatabase : IAsyncDisposable
    {
        private readonly PostgresTestServer _server;
        private readonly AssetBondValuationFixture _fixture;
        private readonly LedgerJournalStoreOptions _ledgerOptions;
        private readonly SecurityMasterOptions _securityOptions;
        private readonly AssetOperationsOptions _assetOptions;
        private SecurityMasterQueryService _securities = null!;
        private PostgresAssetOperationsProjectionStore _positions = null!;
        public PostgresLedgerJournalStore Ledger { get; private set; } = null!;
        public PostgresSecurityMasterPricingStore Prices { get; private set; } = null!;
        public SecurityMasterPricingService Pricing { get; private set; } = null!;
        public RecordRawPriceRequest Observation { get; }

        private BondDatabase(PostgresTestServer server, AssetBondValuationFixture fixture)
        {
            _server = server;
            _fixture = fixture;
            _ledgerOptions = new() { ConnectionString = server.ConnectionString, SchemaName = server.CreateSchemaName("bond_ledger") };
            _securityOptions = new() { ConnectionString = server.ConnectionString, Schema = server.CreateSchemaName("bond_security"), PreloadProjectionCache = false };
            _assetOptions = new() { ConnectionString = server.ConnectionString, Schema = server.CreateSchemaName("bond_positions") };
            Observation = new(AssetBondValuationFixture.SecurityId, "synthetic-dealer", 98m,
                fixture.AsOf.AddHours(-4), "synthetic-price-recorder", SecurityPriceUnit.PercentOfPar)
            { Quotation = fixture.Selection!.Quotation };
        }

        public static async Task<BondDatabase> CreateAsync(AssetBondValuationFixture fixture, CancellationToken ct)
        {
            var server = await PostgresTestServer.CreateAsync("MERIDIAN_LEDGER_CONNECTION_STRING", ct: ct);
            var database = new BondDatabase(server, fixture);
            try
            {
                await new LedgerMigrationRunner(database._ledgerOptions).EnsureMigratedAsync(ct);
                await SecurityMasterTestCapabilityFloor.InitializeAndActivateAsync(server, database._securityOptions, ct);
                await new AssetOperationsMigrationRunner(database._assetOptions).EnsureMigratedAsync(ct);
                database.RestartServices();
                await database.SeedAsync(ct);
                return database;
            }
            catch
            {
                await database.DisposeAsync();
                throw;
            }
        }

        public void RestartServices()
        {
            var events = new PostgresSecurityMasterEventStore(_securityOptions);
            var store = new PostgresSecurityMasterStore(_securityOptions);
            _securities = new(events, store, new SecurityMasterAggregateRebuilder(events, new PostgresSecurityMasterSnapshotStore(_securityOptions)));
            Ledger = new(_ledgerOptions);
            _positions = new(_assetOptions, Ledger);
            Prices = new(_securityOptions);
            Pricing = new(Prices, _securities, NullLogger<SecurityMasterPricingService>.Instance);
        }

        public AssetPositionMarketValuationService CreateValuationService()
            => _fixture.CreateService(Ledger, Pricing, _positions, _securities);

        public async Task SeedHistoricalJournalAsync(LedgerJournalEntryRecord journal, CancellationToken ct)
        {
            await InsertHistoricalJournalAsync(journal, ct);
            if (journal.Entry.JournalEntryId == _fixture.Birth.Journal.Entry.JournalEntryId)
                await SeedHistoricalAcquisitionAsync(ct);
            foreach (var receipt in _fixture.CouponReceipts.Where(item => item.JournalEntryId == journal.Entry.JournalEntryId))
                await SeedHistoricalCouponAsync(receipt, ct);
        }

        private async Task SeedAsync(CancellationToken ct)
        {
            await Ledger.SaveLedgerBookAsync(_fixture.BookRecord(), ct);
            await Ledger.SavePeriodAsync(_fixture.Period with { Version = 0 }, expectedVersion: 0, ct: ct);
            var at = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var empty = JsonSerializer.SerializeToElement(new { });
            var common = JsonSerializer.SerializeToElement(new
            {
                displayName = "Synthetic six-percent bullet bond",
                currency = "USD"
            });
            var provenance = JsonSerializer.SerializeToElement(new
            {
                sourceSystem = "SyntheticRegistrar",
                sourceRecordId = "synthetic-six-percent-bullet",
                asOf = at,
                updatedBy = "synthetic-registrar",
                reason = "Deterministic historical security for the posted-bond valuation fixture."
            });
            var security = new SecurityProjectionRecord(AssetBondValuationFixture.SecurityId, "Bond", SecurityStatusDto.Active,
                "Synthetic six-percent bullet bond", "USD", "InternalCode", AssetBondValuationFixture.Symbol,
                common, SecurityTermsEnvelope.StampDeclaredFormat(JsonSerializer.SerializeToElement(AssetBondValuationFixture.Terms())),
                provenance, 1, at, null, [], []);
            // The fixture explicitly declares historical recording time; current wall-clock time cannot
            // make a newly seeded security unavailable at the independently fixed April 2026 cutoff.
            await new PostgresSecurityMasterEventStore(_securityOptions).AppendAsync(security.SecurityId, 0,
                [new(null, security.SecurityId, 1, "SecurityCreated", at, "synthetic-registrar", null, null,
                    JsonSerializer.SerializeToElement(security, SecurityMasterJsonContext.Default.SecurityProjectionRecord), empty,
                    SecurityMasterEventPayloads.LegacyProjection, SecurityMasterEventPayloads.LegacyProjectionVersion)], ct);
            await new PostgresSecurityMasterStore(_securityOptions).UpsertProjectionAsync(security, ct);
            var origin = new EconomicEventReferenceDto(Guid.Parse("60000000-0000-0000-0000-000000000009"),
                "SyntheticOpeningHolding", 1, new(2025, 1, 1), at, "SyntheticCustodian", "opening-bond",
                SourceContentHash: new string('b', 64), EvidenceLinks: ["evidence://synthetic/bond-opening"])
            { SecurityId = security.SecurityId, BookPositionId = AssetBondValuationFixture.PositionId };
            var role = _fixture.Snapshot.InstrumentRoles.Single() with { OriginEvent = origin, EvidenceLinks = origin.EvidenceLinks };
            var state = _fixture.Snapshot.PositionEconomicStates.Single() with
            { Version = 1, SourceEvent = origin, EvidenceLinks = origin.EvidenceLinks };
            var position = _fixture.Snapshot.BookPositions.Single() with
            { Version = 1, OriginEvent = origin, EvidenceLinks = origin.EvidenceLinks, CurrentEconomicState = state };
            await _positions.UpsertAsync(role, position, state, 0,
                new("synthetic-controller", "evidence://synthetic/holding-review", "Synthetic holding approved for deterministic valuation tests.", at.AddHours(1)), ct);
            _fixture.Security = (await _securities.GetRecordedByIdAsOfAsync(security.SecurityId, _fixture.AsOf, ct))!;
            _fixture.Snapshot = await _positions.GetAsOfAsync(security.SecurityId, AssetBondValuationFixture.BookId, _fixture.Date, ct);
            _fixture.Request = _fixture.Request with { EconomicStateVersion = 1 };
            await Prices.RecordRawPriceAsync(Observation, ct);
            await Prices.UpsertHierarchyAsync(_fixture.Selection!.HierarchySnapshot!, ct);
            var selection = await Pricing.GetGoldenCopyPriceAsOfAsync(security.SecurityId,
                AssetBondValuationFixture.AccountId, _fixture.AsOf, ct);
            _fixture.Request = _fixture.Request with { SelectionReceiptId = selection!.SelectionReceiptId };
            await _fixture.PrepareAccountingEvidenceAsync(ct);
        }

        public ValueTask DisposeAsync() => _server.DisposeAsync();
    }
}
