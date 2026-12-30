using Meridian.Contracts.Banking;
using Meridian.Contracts.PrivateCapital;
using Meridian.FinancialOperations.Banking;
using Meridian.PortfolioRecords.PrivateCapital;
using Meridian.Storage.FundAccounts;

namespace Meridian.Tests.Storage.FundAccounts;

[Trait("Category", "Integration")]
public sealed class PostgresPrivateCapitalRecordStoreTests(FundAccountDatabaseFixture fixture) : IClassFixture<FundAccountDatabaseFixture>
{
    [FundAccountDatabaseFact]
    public async Task ProductionCapture_ReloadAndConcurrentReplayKeepOneSnapshotAndExactSource()
    {
        var scope = new PrivateCapitalScope("private-capital-" + Guid.NewGuid(), "company");
        var store = new PostgresPrivateCapitalRecordStore(fixture.Options);
        var service = new PrivateCapitalRecordService(store, new Authority());
        var evidence = new PrivateCapitalEvidence("ev-012345678901234567890123", "doc", new('a', 64));
        var commitment = await service.CreateAsync(scope, "operator", new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "USD", "Agreement p2", evidence));
        var row = new PrivateCapitalSnapshotInput(commitment.CommitmentId, "2026-09-30", "2026-09-30", "10000000000000.000001", "0", null, "1.25", "100", "GP statement p3");
        var preview = await service.PreviewAsync(scope, "operator", new([row], null, evidence, "Confirmed source values"));
        var command = new AcceptPrivateCapitalImport(preview.BatchId, preview.Fingerprint, Guid.NewGuid());
        var competingService = new PrivateCapitalRecordService(new PostgresPrivateCapitalRecordStore(fixture.Options), new Authority());
        var receipts = await Task.WhenAll(service.AcceptAsync(scope, "operator", command), competingService.AcceptAsync(scope, "operator", command));
        Assert.Equal(receipts[0].SnapshotIds, receipts[1].SnapshotIds);
        var reloaded = await new PrivateCapitalRecordService(new PostgresPrivateCapitalRecordStore(fixture.Options), new Authority()).ReadAsync(scope);
        var snapshot = Assert.Single(reloaded.Snapshots);
        Assert.Equal("10000000000000.000001", snapshot.CommitmentAmount);
        Assert.Equal("0", snapshot.CalledAmount);
        Assert.Null(snapshot.UnfundedAmount);
        Assert.Equal(evidence, snapshot.Evidence);
        Assert.Empty((await store.ReadAsync(scope with { CompanyId = "foreign-company" })));
    }

    [FundAccountDatabaseFact]
    public async Task TreasuryReplayKeepsOneStatementAndPledgePerScopeAcrossConnections()
    {
        var scope = new PrivateCapitalScope("treasury-" + Guid.NewGuid(), "company");
        const string profile = "fund";
        const string actor = "treasurer";
        ExternalLiabilityService Open() => new(new PostgresPrivateCapitalRecordStore(fixture.Options));
        var csv = ExternalLiabilityService.LenderStatementHeader + "\n" + Guid.NewGuid().ToString("D") +
            ",,Example Credit,CreditLine,CAD,2026-06-18,9007199254740993.01,,Floating,,CORRA,1.25,2026-09-01,2027-06-30,0.00,Bonds,120,source-18";
        var preview = await Open().PreviewStatementAsync(scope, profile, csv, actor);
        Assert.Empty((await Open().ListAsync(scope, profile)).Facilities);
        Task<ExternalLiabilityObservationDto> Import() => Open().RecordAsync(scope, profile, preview.Observation, actor);
        var observed = await Task.WhenAll(Import(), Import());
        Assert.Equal(observed[0], observed[1]);
        var current = Assert.Single((await Open().ListAsync(scope, profile)).Facilities).Current;
        Assert.Equal(9007199254740993.01m, current.PrincipalOutstanding);
        Assert.Equal(new DateOnly(2026, 9, 1), current.NextRateResetDate);
        Assert.True((await Open().PreviewStatementAsync(scope, profile, csv, actor)).AlreadyRecorded);

        var date = new DateOnly(2026, 6, 18);
        var pledge = new RecordHoldingPledgeRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            "holding", "XYZ", current.FacilityId, date, 3.25m, "agreement");
        Task<TreasuryEntry<RecordHoldingPledgeRequest>> Save(RecordHoldingPledgeRequest request) =>
            Open().RecordPledgeAsync(scope, profile, request, actor, default);
        var saved = await Task.WhenAll(Save(pledge), Save(pledge));
        Assert.Equal(saved[0], saved[1]);
        await Assert.ThrowsAsync<BankingConflictException>(() => Save(pledge with { Quantity = 4m }));
        var institution = new ConfirmInstitutionRequest(Guid.NewGuid(), Guid.NewGuid(), "Example Credit",
            null, current.FacilityId, "version", "agreement");
        await Open().ConfirmInstitutionAsync(scope, profile, institution, actor, default);
        var funding = new RecordFundingDateRequest(Guid.NewGuid(), pledge.AccountId, date, "CAD", "Interest", -17.50m, "schedule", "version");
        await Open().RecordFundingDateAsync(scope, profile, funding, actor, default);

        var read = await Open().ReadRegisterAsync(scope, profile, default);
        Assert.Equal(pledge, Assert.Single(read.Pledges).Observation);
        Assert.Equal(institution, Assert.Single(read.Institutions).Observation);
        Assert.Equal(funding, Assert.Single(read.Funding).Observation);
        Assert.Empty((await Open().ReadRegisterAsync(scope, "other-fund", default)).Pledges);
        var foreign = scope with { CompanyId = "other-company" };
        Assert.Empty((await Open().ReadRegisterAsync(foreign, profile, default)).Funding);
        Assert.Empty((await Open().ListAsync(foreign, profile)).Facilities);
    }

    [FundAccountDatabaseFact]
    public async Task PrivateValuation_ConcurrentReplayAndCompetingValueKeepOneRowPerDate()
    {
        var scope = new PrivateCapitalScope("private-valuation-" + Guid.NewGuid(), "company");
        var asset = Guid.NewGuid();
        var documents = new Documents();
        PrivateAssetValuationService Open() => new(new PostgresPrivateCapitalRecordStore(fixture.Options), documents);
        var request = new RecordPrivateAssetValuationRequest(Guid.NewGuid(), "2026-09-30", "USD", "10000000000000.000001",
            "Independent appraisal", "appraisal.txt", Convert.ToBase64String("Synthetic appraisal"u8));

        var saved = await Task.WhenAll(Open().RecordAsync(scope, asset, "owner", request), Open().RecordAsync(scope, asset, "owner", request));
        Assert.Equal(saved[0], saved[1]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().RecordAsync(scope, asset, "owner", request with { ValuationId = Guid.NewGuid() }));
        var corrected = await Open().RecordAsync(scope, asset, "owner",
            request with { ValuationId = Guid.NewGuid(), Value = "5", Note = "Typo", SupersedesValuationId = request.ValuationId });

        var standing = (await Open().ReadAsync(scope, [asset]))[asset];
        Assert.Equal(corrected.ValuationId, standing.Current!.ValuationId);
        Assert.Equal("10000000000000.000001", standing.History.Single(row => row.ValuationId == request.ValuationId).Value);
        Assert.Equal(2, standing.History.Count);
        Assert.Empty((await Open().ReadAsync(scope with { CompanyId = "other-company" }, [asset]))[asset].History);
    }

    [FundAccountDatabaseFact]
    public async Task FailedSqlBatchRollsBackEveryRow_AndMissingScopeIsRefused()
    {
        var scope = new PrivateCapitalScope("private-capital-" + Guid.NewGuid(), "company");
        var store = new PostgresPrivateCapitalRecordStore(fixture.Options);
        var id = Guid.NewGuid();
        await Assert.ThrowsAnyAsync<Exception>(() => store.AppendAsync(scope, _ =>
            [new("test", id, "{}"), new("test", id, "{}")]));
        Assert.Empty(await store.ReadAsync(scope));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.ReadAsync(new("", "")));
    }

    private sealed class Documents : IPrivateAssetValuationDocuments
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> _kept = new();

        public Task<PrivateCapitalEvidence> RetainAsync(PrivateCapitalScope scope, Guid privateAssetId, Guid valuationId,
            string fileName, string contentType, byte[] content, string actor, CancellationToken ct)
        {
            _kept[valuationId.ToString()] = content;
            return Task.FromResult(new PrivateCapitalEvidence("vault", valuationId.ToString(), Meridian.Contracts.Integrity.Sha256Digest.Compute(content)));
        }

        public Task<byte[]?> OpenAsync(PrivateCapitalScope scope, PrivateCapitalEvidence document, CancellationToken ct)
            => Task.FromResult(_kept.GetValueOrDefault(document.DocumentId));
    }

    private sealed class Authority : IPrivateCapitalRecordAuthority
    {
        public Task<PrivateCapitalChoices> ChoicesAsync(PrivateCapitalScope scope, CancellationToken ct) => Task.FromResult(new PrivateCapitalChoices([], []));
        public Task<PrivateCapitalVehicle> ValidateRegisterAsync(PrivateCapitalScope scope, Guid entityId, Guid securityId, string currency, CancellationToken ct)
            => Task.FromResult(new PrivateCapitalVehicle("Vehicle", "Buyout", 2021, 7));
        public Task ValidateEvidenceAsync(PrivateCapitalScope scope, PrivateCapitalEvidence evidence, CancellationToken ct) => Task.CompletedTask;
    }
}
