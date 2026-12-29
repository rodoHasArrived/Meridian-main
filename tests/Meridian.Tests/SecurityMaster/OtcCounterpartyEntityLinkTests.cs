using FluentAssertions;
using Meridian.Application.EntityMaster;
using Meridian.Contracts.EntityMaster;
using Meridian.Contracts.Operations;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.EntityMaster;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// ADR-033 stage 1: an OTC master agreement's counterparty is linked to the entity master by LEI only, and
/// counterparty exposure groups by the counterparty's ultimate parent as of the valuation date with an
/// explicit unlinked bucket. Synthetic entities and snapshots only.
/// </summary>
public sealed class OtcCounterpartyEntityLinkTests
{
    private const string BankLei = "5493001KJTIIGC8Y1R12";
    private const string BrokerLei = "529900T8BM49AURSDO55";
    private static readonly DateOnly AsOf = new(2026, 6, 30);

    [Fact]
    public async Task Linker_FindsOrRegistersByLei_AndNeverByName()
    {
        var master = new InMemoryEntityMasterStore();
        var linker = new OtcCounterpartyEntityLinker(master);

        var first = await linker.LinkAsync(Request("Big Bank plc", BankLei), "casey");
        first.CounterpartyEntityId.Should().NotBeNull();
        (await master.FindByLeiAsync(BankLei))!.EntityId.Should().Be(first.CounterpartyEntityId!.Value);

        // A second agreement with the same LEI under a different display name joins the same entity.
        var second = await linker.LinkAsync(Request("BIG BANK", BankLei.ToLowerInvariant()), "casey");
        second.CounterpartyEntityId.Should().Be(first.CounterpartyEntityId);

        // A name that matches a registered entity, without an LEI, links nothing.
        var byName = await linker.LinkAsync(Request("Big Bank plc", null), "casey");
        byName.CounterpartyEntityId.Should().BeNull();

        // A caller-supplied link is replaced by the LEI's entity, and cleared without an LEI.
        var spoofed = await linker.LinkAsync(Request("Big Bank plc", BankLei) with { CounterpartyEntityId = Guid.NewGuid() }, "casey");
        spoofed.CounterpartyEntityId.Should().Be(first.CounterpartyEntityId);
        (await linker.LinkAsync(Request("Big Bank plc", null) with { CounterpartyEntityId = Guid.NewGuid() }, "casey"))
            .CounterpartyEntityId.Should().BeNull();
    }

    [Fact]
    public async Task Linker_RecordsNoLink_ForAnLeiTheEntityMasterCannotHold()
    {
        var linker = new OtcCounterpartyEntityLinker(new InMemoryEntityMasterStore());
        var linked = await linker.LinkAsync(Request("Odd Bank", "5493001KJTIIGC8Y1-12"), "casey");
        linked.CounterpartyEntityId.Should().BeNull();
    }

    [Fact]
    public async Task Linker_RegistersNothing_ForAnAgreementTheRulesRefuse()
    {
        var master = new InMemoryEntityMasterStore();
        var linker = new OtcCounterpartyEntityLinker(master);
        await FluentActions.Awaiting(() => linker.LinkAsync(Request(" ", BankLei), "casey")).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => linker.LinkAsync(Request("Big Bank", BankLei) with { OurEntity = "" }, "casey")).Should().ThrowAsync<ArgumentException>();
        (await master.FindByLeiAsync(BankLei)).Should().BeNull();
    }

    [Fact]
    public async Task Concentration_CountsAFullyMarkedNettingSetWithoutCollateral_ButNotOneWithAnUnmarkedContract()
    {
        var contracts = new FakeOtcContractStore();
        var snapshots = new FakeSnapshotStore();
        var agreement = contracts.AddAgreement(null, null);
        var uncollateralised = contracts.AddNettingSet(agreement);
        var partlyMarked = contracts.AddNettingSet(agreement);
        OtcContractValuationDto Contract(decimal? mark) => new(Guid.NewGuid(), Guid.NewGuid(), AsOf,
            mark is null ? OtcValuationStatus.Unvalued : OtcValuationStatus.Valued, mark, "USD", "observed", [],
            mark is null ? [new(OtcValuationBlockerCodes.MissingValuation, "No mark")] : [], DataProvenance.Simulated);
        var noCollateral = new OtcValuationBlockerDto(OtcValuationBlockerCodes.NoCollateralAgreement, "No collateral agreement");
        snapshots.Add(Snapshot(uncollateralised, agreement, "USD", OtcNettingBasis.CloseOutNet, 75_000m, 75_000m, OtcExposureSnapshotStatus.Incomplete) with
        { Contracts = [Contract(75_000m)], Blockers = [noCollateral] });
        snapshots.Add(Snapshot(partlyMarked, agreement, "USD", OtcNettingBasis.CloseOutNet, 10m, 10m, OtcExposureSnapshotStatus.Incomplete) with
        { Contracts = [Contract(10m), Contract(null)], Blockers = [noCollateral, new(OtcValuationBlockerCodes.MissingValuation, "No mark")] });

        var report = (await new CounterpartyConcentrationService(contracts, snapshots, new InMemoryEntityMasterStore()).ComputeAsync(AsOf))!;

        report.Unlinked.Should().ContainSingle().Which.CreditExposure.Should().Be(75_000m);
        report.IncompleteNettingSetIds.Should().Equal(partlyMarked);
    }

    [Fact]
    public void Rules_ClearTheLink_WhenTheAgreementHasNoLei()
    {
        var normalized = OtcContractRules.Normalize(Request("Big Bank", null) with { CounterpartyEntityId = Guid.NewGuid() });
        normalized.CounterpartyEntityId.Should().BeNull();
        var kept = Guid.NewGuid();
        OtcContractRules.Normalize(Request("Big Bank", BankLei) with { CounterpartyEntityId = kept }).CounterpartyEntityId.Should().Be(kept);
        FluentActions.Invoking(() => OtcContractRules.Normalize(Request("Big Bank", BankLei) with { CounterpartyEntityId = Guid.Empty }))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task Concentration_GroupsByUltimateParentAsOfTheDate_AndReportsUnlinkedExposure()
    {
        var master = new InMemoryEntityMasterStore();
        var group = await master.CreateEntityAsync(new CreateLegalEntityRequest("Bank Group", "HWUPKR0MPOU8FGXBT394", null, "GB"), "ops");
        var otherGroup = await master.CreateEntityAsync(new CreateLegalEntityRequest("Other Group", null, null, "US"), "ops");
        var bank = await master.CreateEntityAsync(new CreateLegalEntityRequest("Big Bank plc", BankLei, null, "GB"), "ops");
        var broker = await master.CreateEntityAsync(new CreateLegalEntityRequest("Broker LLC", BrokerLei, null, "US"), "ops");
        await master.SetParentAsync(bank.EntityId, otherGroup.EntityId, new DateOnly(2026, 1, 1), "ops");
        // The bank changes parent mid-period: the report date decides which group it rolls into.
        await master.SetParentAsync(bank.EntityId, group.EntityId, new DateOnly(2026, 6, 1), "ops");
        await master.SetParentAsync(broker.EntityId, group.EntityId, new DateOnly(2026, 1, 1), "ops");

        var contracts = new FakeOtcContractStore();
        var snapshots = new FakeSnapshotStore();
        var bankAgreement = contracts.AddAgreement(bank.EntityId, BankLei);
        var brokerAgreement = contracts.AddAgreement(broker.EntityId, BrokerLei);
        var unlinkedAgreement = contracts.AddAgreement(null, null);
        var bankUsd = contracts.AddNettingSet(bankAgreement);
        var bankEur = contracts.AddNettingSet(bankAgreement);
        var brokerUsd = contracts.AddNettingSet(brokerAgreement);
        var unlinkedUsd = contracts.AddNettingSet(unlinkedAgreement);
        var notValued = contracts.AddNettingSet(brokerAgreement);
        var incomplete = contracts.AddNettingSet(unlinkedAgreement);
        snapshots.Add(Snapshot(bankUsd, bankAgreement, "USD", OtcNettingBasis.CloseOutNet, net: 1_000m, grossPositive: 4_000m));
        snapshots.Add(Snapshot(bankEur, bankAgreement, "EUR", OtcNettingBasis.CloseOutNet, net: -500m, grossPositive: 100m));
        snapshots.Add(Snapshot(brokerUsd, brokerAgreement, "USD", OtcNettingBasis.Gross, net: -50m, grossPositive: 250m));
        snapshots.Add(Snapshot(unlinkedUsd, unlinkedAgreement, "USD", OtcNettingBasis.CloseOutNet, net: 75m, grossPositive: 75m));
        snapshots.Add(Snapshot(incomplete, unlinkedAgreement, "USD", OtcNettingBasis.CloseOutNet, net: 9_999m, grossPositive: 9_999m,
            status: OtcExposureSnapshotStatus.Incomplete));

        var service = new CounterpartyConcentrationService(contracts, snapshots, master);
        var report = (await service.ComputeAsync(AsOf))!;

        var usd = report.Groups.Should().ContainSingle(item => item.Currency == "USD").Subject;
        usd.UltimateParentEntityId.Should().Be(group.EntityId);
        usd.LegalName.Should().Be("Bank Group");
        usd.CreditExposure.Should().Be(1_250m);
        usd.CounterpartyEntityIds.Should().BeEquivalentTo([bank.EntityId, broker.EntityId]);
        usd.NettingSetIds.Should().BeEquivalentTo([bankUsd, brokerUsd]);
        // Close-out net and negative: no credit exposure, but the group still names the netting set.
        report.Groups.Should().ContainSingle(item => item.Currency == "EUR").Which.CreditExposure.Should().Be(0m);
        report.Unlinked.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new CounterpartyUnlinkedExposureDto("USD", 75m, [unlinkedAgreement], [unlinkedUsd]));
        report.NotValuedNettingSetIds.Should().Equal(notValued);
        report.IncompleteNettingSetIds.Should().Equal(incomplete);

        // Before the parent change the bank rolls up to its earlier group.
        snapshots.ShiftAll(new DateOnly(2026, 3, 31));
        var earlier = (await service.ComputeAsync(new DateOnly(2026, 3, 31)))!;
        earlier.Groups.Where(item => item.Currency == "USD").Select(item => (item.UltimateParentEntityId, item.CreditExposure))
            .Should().BeEquivalentTo([(otherGroup.EntityId, 1_000m), (group.EntityId, 250m)]);
    }

    [Fact]
    public async Task Concentration_IsUnavailable_WithoutTheStoresItNeeds()
    {
        var service = new CounterpartyConcentrationService(new FakeOtcContractStore(), null, new InMemoryEntityMasterStore());
        (await service.ComputeAsync(AsOf)).Should().BeNull();
    }

    private static UpsertOtcMasterAgreementRequest Request(string counterparty, string? lei)
        => new(null, counterparty, lei, "Meridian Master Fund", null, OtcMasterAgreementType.Isda2002, new DateOnly(2024, 1, 15));

    private static OtcExposureSnapshotDto Snapshot(Guid nettingSetId, Guid agreementId, string currency, OtcNettingBasis basis,
        decimal net, decimal grossPositive, OtcExposureSnapshotStatus status = OtcExposureSnapshotStatus.Complete)
        => new(Guid.NewGuid(), nettingSetId, agreementId, null, AsOf, 1, OtcExposureRules.RuleVersion, currency, basis, status,
            DataProvenance.Simulated, 1, null, [], grossPositive, Math.Max(grossPositive - net, 0m), net, null, null, [], [], [], null,
            "sha", "test", DateTimeOffset.UtcNow);

    private sealed class FakeOtcContractStore : IOtcContractStore
    {
        private readonly List<OtcMasterAgreementDto> _agreements = [];
        private readonly Dictionary<Guid, List<Guid>> _nettingSets = [];

        public Guid AddAgreement(Guid? counterpartyEntityId, string? lei)
        {
            var id = Guid.NewGuid();
            _agreements.Add(new OtcMasterAgreementDto(id, "Counterparty", lei, "Fund", null, OtcMasterAgreementType.Isda2002,
                new DateOnly(2024, 1, 1), null, null, 1, "test", DateTimeOffset.UtcNow, counterpartyEntityId));
            _nettingSets[id] = [];
            return id;
        }

        public Guid AddNettingSet(Guid agreementId)
        {
            var id = Guid.NewGuid();
            _nettingSets[agreementId].Add(id);
            return id;
        }

        public Task<IReadOnlyList<OtcMasterAgreementDto>> ListMasterAgreementsAsync(string? counterparty = null, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<OtcMasterAgreementDto>>(_agreements.ToArray());

        public Task<IReadOnlyList<Guid>> ListNettingSetIdsAsync(Guid masterAgreementId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Guid>>(_nettingSets[masterAgreementId].Order().ToArray());

        public Task<OtcMasterAgreementDto> UpsertMasterAgreementAsync(UpsertOtcMasterAgreementRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OtcMasterAgreementDto?> GetMasterAgreementAsync(Guid agreementId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OtcCollateralAgreementDto> UpsertCollateralAgreementAsync(UpsertOtcCollateralAgreementRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OtcCollateralAgreementDto?> GetCollateralAgreementAsync(Guid collateralAgreementId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OtcNettingSetDto> UpsertNettingSetAsync(UpsertOtcNettingSetRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OtcNettingSetViewDto?> GetNettingSetAsync(Guid nettingSetId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OtcContractDto> UpsertContractAsync(UpsertOtcContractRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OtcContractDto?> GetContractAsync(Guid contractId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<OtcContractDto>> ListContractsForSecurityAsync(Guid securityId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeSnapshotStore : IOtcCollateralStore
    {
        private List<OtcExposureSnapshotDto> _snapshots = [];

        public void Add(OtcExposureSnapshotDto snapshot) => _snapshots.Add(snapshot);

        public void ShiftAll(DateOnly asOf) => _snapshots = _snapshots.Select(item => item with { AsOfDate = asOf }).ToList();

        public Task<IReadOnlyList<OtcExposureSnapshotDto>> ListExposureSnapshotsAsync(Guid nettingSetId, DateOnly? asOfDate = null, bool latestVersionOnly = true, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<OtcExposureSnapshotDto>>(_snapshots
                .Where(item => item.NettingSetId == nettingSetId && (asOfDate is null || item.AsOfDate == asOfDate)).ToArray());

        public Task<OtcExposureSnapshotDto> AppendExposureSnapshotAsync(OtcExposureSnapshotDto snapshot, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OtcExposureSnapshotDto?> GetExposureSnapshotAsync(Guid snapshotId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OtcCollateralBalanceDto> UpsertCollateralBalanceAsync(UpsertOtcCollateralBalanceRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<OtcCollateralBalanceDto>> ListCollateralBalancesAsync(Guid collateralAgreementId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Guid>> ListNettingSetsUnderCollateralAgreementAsync(Guid collateralAgreementId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OtcMarginCallDto> IssueMarginCallAsync(IssueOtcMarginCallRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OtcMarginCallDto> TransitionMarginCallAsync(TransitionOtcMarginCallRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OtcMarginCallDto?> GetMarginCallAsync(Guid callId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<OtcMarginCallDto>> ListMarginCallsAsync(Guid nettingSetId, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
