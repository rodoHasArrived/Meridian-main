using System.Text.Json;
using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Integrity;
using Meridian.Storage.DirectLending;

namespace Meridian.Tests.Application.DirectLending;

public sealed class DirectLendingServicerStatementStoreTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("meridian-statement-store-");
    private string Snapshot => Path.Combine(_root.FullName, "servicer-statement-batches.json");

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public async Task FileStore_SerializesConcurrentWritersAndRejectsASecondLeaseAcrossSnapshotReplacement()
    {
        using (var store = new FileServicerStatementBatchStore(_root.FullName))
        {
            var original = await store.LoadAsync();
            var writes = await Task.WhenAll(store.TryCommitAsync(0, original), store.TryCommitAsync(0, original));
            writes.Should().ContainSingle(written => written);

            Action open = () => new FileServicerStatementBatchStore(_root.FullName).Dispose();
            open.Should().Throw<IOException>();
        }

        using var restarted = new FileServicerStatementBatchStore(_root.FullName);
        (await restarted.LoadAsync()).Version.Should().Be(1);
        (await restarted.TryCommitAsync(0, ServicerStatementState.Empty)).Should().BeFalse();
        File.Delete(Snapshot);
        Func<Task> reload = () => restarted.LoadAsync();
        await reload.Should().ThrowAsync<InvalidDataException>();
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"batches":null,"loanNumbers":[]}""")]
    [InlineData("""{"batches":[],"loanNumbers":null}""")]
    [InlineData("""{"batches":[]}""")]
    [InlineData("""{"batches":[],"batches":[],"loanNumbers":[]}""")]
    [InlineData("""{"batches":[],"loanNumbers":[],"version":2}""")]
    [InlineData("""["meridian.servicer-state",3,{},""]""")]
    public async Task FileStore_DoesNotTreatInvalidHistoryAsEmpty(string json)
    {
        await File.WriteAllTextAsync(Snapshot, json);
        using var store = new FileServicerStatementBatchStore(_root.FullName);
        Func<Task> load = () => store.LoadAsync();
        await load.Should().ThrowAsync<JsonException>();
        Func<Task> replace = () => store.TryCommitAsync(0, ServicerStatementState.Empty);
        await replace.Should().ThrowAsync<JsonException>();
        (await File.ReadAllTextAsync(Snapshot)).Should().Be(json);
    }

    [Fact]
    public async Task FileStore_RequiresExplicitDigestPinnedMigrationAndRetainsUnknownAndCompletedAttempts()
    {
        var original = LegacyHistory(Guid.NewGuid());
        var digest = Sha256Digest.ComputeUtf8(original);
        await File.WriteAllTextAsync(Snapshot, original);
        using var store = new FileServicerStatementBatchStore(_root.FullName);
        var prior = await store.LoadAsync();
        prior.IsLegacy.Should().BeTrue();
        Func<Task> update = () => store.TryCommitAsync(0, prior);
        await update.Should().ThrowAsync<InvalidOperationException>();
        Func<Task> wrongSource = () => store.MigrateLegacyAsync(Sha256Digest.ComputeUtf8("another file"));
        await wrongSource.Should().ThrowAsync<InvalidDataException>();
        (await File.ReadAllTextAsync(Snapshot)).Should().Be(original);

        await store.MigrateLegacyAsync(digest);
        await store.MigrateLegacyAsync(digest);
        var state = await store.LoadAsync();
        state.Version.Should().Be(1);
        state.IsLegacy.Should().BeFalse();
        state.MigratedFromSha256.Should().Be(digest);
        state.Batches.Should().BeEquivalentTo(prior.Batches);
        state.Batches.Single().ApplyAttempts.Select(a => a.Applied).Should().Equal(true, null);
        (await File.ReadAllTextAsync(Snapshot + ".backup-" + digest)).Should().Be(original);

        var encoded = await File.ReadAllTextAsync(Snapshot);
        Action downgrade = () => JsonSerializer.Deserialize<ServicerStatementState>(encoded);
        downgrade.Should().Throw<JsonException>();
        Func<Task> discard = () => store.TryCommitAsync(state.Version, state with { Batches = [] });
        await discard.Should().ThrowAsync<InvalidOperationException>();

        await File.WriteAllTextAsync(Snapshot, encoded.Replace("ReadyToApply", "Applied", StringComparison.Ordinal));
        Func<Task> damaged = () => store.LoadAsync();
        await damaged.Should().ThrowAsync<JsonException>();

        await File.WriteAllTextAsync(Snapshot, original);
        Func<Task> rollback = () => store.MigrateLegacyAsync(digest);
        await rollback.Should().ThrowAsync<InvalidDataException>("a v1 writer cannot replace an initialized v2 store");
    }

    [Fact]
    public async Task FileStore_RejectsDanglingAttemptsBeforeMigration()
    {
        var text = LegacyHistory(Guid.NewGuid()).Replace("\"rowId\":\"B\",\"mode\"", "\"rowId\":\"Z\",\"mode\"", StringComparison.Ordinal);
        await File.WriteAllTextAsync(Snapshot, text);
        using var store = new FileServicerStatementBatchStore(_root.FullName);
        Func<Task> migrate = () => store.MigrateLegacyAsync(Sha256Digest.ComputeUtf8(text));
        await migrate.Should().ThrowAsync<JsonException>();
        (await File.ReadAllTextAsync(Snapshot)).Should().Be(text);
    }

    [Fact]
    public async Task PostgresStore_CutoverChecksFullCoverageAndResumesOnlyFromThePinnedBackup()
    {
        var id = Guid.NewGuid();
        var original = LegacyHistory(id);
        var digest = Sha256Digest.ComputeUtf8(original);
        await File.WriteAllTextAsync(Snapshot, original);
        var db = new Database();
        var store = new PostgresServicerStatementBatchStore(db, _root.FullName);
        Func<Task> read = () => store.LoadAsync();
        await read.Should().ThrowAsync<InvalidDataException>();
        Func<Task> migrate = () => store.MigrateLegacyAsync(digest);
        await migrate.Should().ThrowAsync<InvalidDataException>("the SQL report is missing");
        (await File.ReadAllTextAsync(Snapshot)).Should().Be(original);

        var reports = new Dictionary<Guid, RemittanceReportEvidence> { [id] = new("mismatch", [Guid.NewGuid(), Guid.NewGuid()]) };
        db.Snapshot = db.Snapshot with { TransactionReportIds = [id], TransactionReports = reports };
        await migrate.Should().ThrowAsync<InvalidDataException>("a batch ID alone cannot prove matching evidence");
        reports[id] = reports[id] with { FileHash = Sha256Digest.ComputeUtf8("v1 fixture") };
        db.InterruptNextCommit = true;
        await migrate.Should().ThrowAsync<TimeoutException>();
        (await File.ReadAllTextAsync(Snapshot + ".backup-" + digest)).Should().Be(original);
        using (var file = new FileServicerStatementBatchStore(_root.FullName))
        {
            Func<Task> local = () => file.LoadAsync();
            await local.Should().ThrowAsync<JsonException>("the cutover disabled file-only writes");
        }

        await migrate();
        await migrate();
        (await store.LoadAsync()).Batches.Single().ApplyAttempts.Should().HaveCount(2);
        db.Snapshot.Version.Should().Be(1);
        db.Snapshot = db.Snapshot with { HasLegacyIntake = true };
        await read.Should().ThrowAsync<InvalidDataException>();
        db.Snapshot = db.Snapshot with { HasLegacyIntake = false, TransactionReportIds = [id, Guid.NewGuid()] };
        await read.Should().ThrowAsync<InvalidDataException>();
        db.Snapshot = db.Snapshot with { TransactionReportIds = [id], Json = null };
        await read.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task InMemoryCommand_ValidatesExactRequestAndLoanVersionBeforeMutation()
    {
        var loans = new InMemoryDirectLendingService();
        var loan = await loans.CreateLoanAsync(DirectLendingServicerStatementServiceTests.BuildCreateRequest("DL-FENCE"));
        var date = loan.EffectiveDate;
        await loans.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(date));
        var current = (await loans.RebuildStateFromHistoryAsync(loan.LoanId))!;
        var request = new AssessFeeRequest("Servicing", 15m, date, null);
        var fence = new RemittanceFence(Guid.NewGuid(), 1, Guid.NewGuid(), Guid.NewGuid(), loan.LoanId,
            Sha256Digest.ComputeUtf8("test fee"), current.AggregateVersion, loan.CurrentTermsVersion,
            loan.TermsVersions.Single().TermsHash, 0, "loan.fee-assessed")
        { RequestHash = RemittanceFence.HashRequest(request) };
        var metadata = new DirectLendingCommandMetadataDto(fence.CommandId, null, null, "unit-test", false)
        { Remittance = fence };

        Func<Task> altered = () => loans.AssessFeeAsync(loan.LoanId, request with { Amount = 115m }, metadata);
        await altered.Should().ThrowAsync<DirectLendingCommandException>();
        Func<Task> stale = () => loans.AssessFeeAsync(loan.LoanId, request,
            metadata with { Remittance = fence with { AggregateVersion = current.AggregateVersion - 1 } });
        await stale.Should().ThrowAsync<DirectLendingCommandException>();
        (await loans.AssessFeeAsync(loan.LoanId, request, metadata))!.Balances.FeesAccruedUnpaid.Should().Be(15m);
        Func<Task> replay = () => loans.AssessFeeAsync(loan.LoanId, request, metadata);
        await replay.Should().ThrowAsync<DirectLendingCommandException>();
        (await loans.GetServicingStateAsync(loan.LoanId))!.Balances.FeesAccruedUnpaid.Should().Be(15m);
    }

    [Fact]
    public async Task StatementReads_RecheckTheFullAuthorizedScopeBeforeExposingOrRevokingEvidence()
    {
        var loans = new InMemoryDirectLendingService();
        var loan = await loans.CreateLoanAsync(DirectLendingServicerStatementServiceTests.BuildCreateRequest("DL-SCOPE"));
        await loans.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(loan.EffectiveDate));
        var binding = new ServicerSourceBinding("tenant", "entity", "provider", "source-account", "fund", "cash",
            [loan.LoanId], LedgerBookId: Guid.NewGuid());
        using var store = new FileServicerStatementBatchStore(_root.FullName);
        DirectLendingServicerStatementService Service(ServicerSourceBinding source)
            => new(loans, store, new ServicerSourcePolicy([source]));
        var service = Service(binding);
        var imported = await service.ImportAsync(new ServicerStatementImportRequestDto(
            ServicerStatementKind.Remittance, "Source", loan.EffectiveDate, "csv", null,
            "rowId,sourceEventId,securitySymbol,servicerLoanNumber,grossAmount,principalAmount,currency\n" +
            "row-1,receipt-1,DL-SCOPE,number-1,500,500,USD", FundAccountId: "fund", CashAccountId: "cash"));
        imported.BatchId.Should().NotBeEmpty();
        var version = (await store.LoadAsync()).Version;
        foreach (var changed in new[]
        {
            binding with { TenantId = "another" }, binding with { EntityId = "another" },
            binding with { SourceBindingId = "another" }, binding with { SourceAccountId = "another" },
            binding with { FundAccountId = "another" }, binding with { CashAccountId = "another" },
            binding with { LoanIds = [Guid.NewGuid()] }, binding with { LedgerBookId = Guid.NewGuid() }
        })
        {
            var denied = Service(changed);
            (await denied.GetBatchAsync(imported.BatchId)).Should().BeNull();
            (await denied.GetRowsAsync(imported.BatchId)).Should().BeEmpty();
            (await denied.ListBatchesAsync()).Should().BeEmpty();
            (await denied.ListServicerLoanNumbersAsync()).Should().BeEmpty();
            (await denied.RemoveServicerLoanNumberAsync("Source", "number-1")).Should().BeFalse();
        }

        (await store.LoadAsync()).Version.Should().Be(version);
        (await service.RemoveServicerLoanNumberAsync("Source", "number-1")).Should().BeTrue();
        var state = await store.LoadAsync();
        state.Revocations.Should().ContainSingle();
        state.LoanNumbers.Should().BeEmpty();
        state.Batches.Single().Batch.Rows.Single().Status.Should().Be(ServicerStatementRowStatus.Rejected);
        state.Version.Should().Be(version + 1, "the mapping and dependent authorization are revoked together");
    }

    // Handwritten v1 bytes avoid retroactively adding new DTO members to the migration fixture.
    private static string LegacyHistory(Guid batchId)
    {
        var hash = Sha256Digest.ComputeUtf8("v1 fixture");
        string Row(string id, string status) => $$"""
            {"rowId":"{{id}}","kind":"Remittance","rowNumber":1,"status":"{{status}}",
             "loanId":"9b04d5ad-3975-4ee1-9815-c51436fc6205","securityId":null,"securitySymbol":null,
             "externalLoanReference":null,"servicerLoanNumber":null,"borrowerReference":null,
             "fundAccountId":null,"cashAccountId":null,"statementDate":"2026-05-01",
             "effectiveDate":"2026-05-01","settlementDate":null,"principalOutstanding":null,
             "interestAccruedUnpaid":null,"feesAccruedUnpaid":null,"penaltyAccruedUnpaid":null,
             "commitmentAvailable":null,"grossAmount":10,"principalAmount":10,"interestAmount":null,
             "feeAmount":null,"penaltyAmount":null,"currency":"USD","externalRef":null,
             "rowHash":"{{Sha256Digest.ComputeUtf8(id)}}","rawPayloadJson":"{}"}
            """;
        return $$"""
            {"batches":[{"batch":{"batchId":"{{batchId}}","kind":"Remittance","servicerName":"Servicer",
             "statementDate":"2026-05-01","sourceFormat":"csv","sourceFileName":null,
             "rawPayloadHash":"{{hash}}","rowCount":2,"mappedRowCount":2,"unmappedRowCount":0,
             "duplicateRowCount":0,"readyToApplyRowCount":1,"appliedRowCount":1,"status":"Imported",
             "rows":[{{Row("A", "Applied")}},{{Row("B", "ReadyToApply")}}],"issues":[],"suggestedActions":[]},
             "applyAttempts":[{"rowId":"A","mode":"ApplyPrincipalPayment","startedAtUtc":"2026-05-02T01:00:00Z",
             "completedAtUtc":"2026-05-02T01:00:01Z","applied":true},
             {"rowId":"B","mode":"ApplyPrincipalPayment","startedAtUtc":"2026-05-02T01:01:00Z"}]}],
             "loanNumbers":[]}
            """;
    }

    private sealed class Database : IServicerRemittanceStore
    {
        public RemittanceSnapshot Snapshot { get; set; } = new(0, null, []);
        public bool InterruptNextCommit { get; set; }

        public Task<RemittanceSnapshot> LoadRemittanceStateAsync(CancellationToken ct = default)
            => Task.FromResult(Snapshot);

        public Task<bool> TrySaveRemittanceStateAsync(long expectedVersion, string json,
            IReadOnlyList<RemittanceFence> activeClaims, RemittanceReport? report, CancellationToken ct = default)
        {
            if (InterruptNextCommit)
            {
                InterruptNextCommit = false;
                throw new TimeoutException();
            }
            if (expectedVersion != Snapshot.Version)
                return Task.FromResult(false);
            Snapshot = Snapshot with { Json = json, Version = expectedVersion + 1 };
            return Task.FromResult(true);
        }
    }
}
