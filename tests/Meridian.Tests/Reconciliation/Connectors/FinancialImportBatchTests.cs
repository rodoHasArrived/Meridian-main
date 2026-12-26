using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Storage.Reconciliation;
using Meridian.Tests.Storage;
using Meridian.TestSupport;
using Npgsql;

namespace Meridian.Tests.Reconciliation.Connectors;

public sealed partial class FinancialImportBatchTests : IDisposable
{
    private readonly string _root = StatementConnectorTestData.CreateTempRoot("meridian-batches");
    private readonly TestAuthority _authority = new();
    private readonly FinancialImportSubject _subject = new("alpha", "finance",
        new(Guid.NewGuid().ToString("D"), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D")),
        new(2026, 6, 1), new(2026, 6, 30), "Synthetic broker", "FUND-A", "broker");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class TestAuthority : IStatementFetchIngestionAuthority, ICloseReadinessSubjectSource
    {
        public bool Bound { get; set; } = true;
        public bool Closed { get; set; }
        public Func<StatementFetchIngestionCommand, CancellationToken, Task<StatementImportCommitResultDto>>? Ingestion { get; set; }

        public Task<bool> IsPeriodClosedAsync(StatementFetchAuthorizationCommand command, CancellationToken ct = default) =>
            Task.FromResult(Closed);

        public Task<StatementAccountingScope> AuthorizeAsync(StatementFetchAuthorizationCommand command, CancellationToken ct = default) =>
            Closed ? throw new InvalidOperationException("Period closed.") : AuthorizeRetainedAsync(command, ct);

        public Task<StatementAccountingScope> AuthorizeRetainedAsync(StatementFetchAuthorizationCommand command, CancellationToken ct = default) =>
            command.TenantId == "alpha" && command.CompanyId == "finance"
                ? Task.FromResult(command.AccountingScope) : throw new UnauthorizedAccessException();

        public Task<CloseReadinessSubjectDto?> GetSubjectAsync(CloseReadinessScopeDto scope, CancellationToken ct = default) =>
            Task.FromResult<CloseReadinessSubjectDto?>(new(scope, Bound ? "Ready" : "ScopeMismatch", DateTimeOffset.UtcNow, "v1", []));

        public Task<StatementImportCommitResultDto> IngestAsync(StatementFetchIngestionCommand command, CancellationToken ct = default)
            => Ingestion?.Invoke(command, ct) ?? throw new InvalidOperationException("A staged batch must not call publication.");
    }

    [Fact]
    public async Task FileStoreRetainsSeparateAccountsAndAllowsOneConcurrentWriter()
        => await VerifyStoreAsync(() => new FileFinancialImportStore(_root));

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task PostgresMigrationAndConcurrentHeadsRetainAccountHistory()
    {
        await using var server = await PostgresTestServer.CreateAsync("MERIDIAN_LEDGER_CONNECTION_STRING");
        var schema = server.CreateSchemaName("financial_batches");
        await VerifyStoreAsync(() => new PostgresFinancialImportStore(server.ConnectionString, schema));

        await using var connection = new NpgsqlConnection(server.ConnectionString);
        await connection.OpenAsync();
        var table = $"{schema}.financial_import_evidence";
        foreach (var sql in new[] { $"UPDATE {table} SET payload = payload", $"DELETE FROM {table}", $"TRUNCATE {table}" })
        {
            await using var command = new NpgsqlCommand(sql, connection);
            var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
            error.SqlState.Should().Be(PostgresErrorCodes.ObjectNotInPrerequisiteState);
            error.MessageText.Should().Contain("immutable");
        }

        // Even an otherwise well-formed INSERT cannot claim another payload's digest.
        var account = Sha256Digest.ComputeUtf8("account");
        await using var corrupt = new NpgsqlCommand(
            $"INSERT INTO {table}(account_key, digest, payload) VALUES (@account, @digest, @bytes)", connection);
        corrupt.Parameters.AddWithValue("account", account);
        corrupt.Parameters.AddWithValue("digest", Sha256Digest.ComputeUtf8("different"));
        var bytes = "source"u8.ToArray();
        corrupt.Parameters.AddWithValue("bytes", bytes);
        (await Assert.ThrowsAsync<PostgresException>(() => corrupt.ExecuteNonQueryAsync()))
            .SqlState.Should().Be(PostgresErrorCodes.CheckViolation);

        var reopened = new PostgresFinancialImportStore(server.ConnectionString, schema);
        var digest = await reopened.RetainAsync(account, bytes, default);
        (await reopened.EvidenceAsync(account, digest, default)).Should().Equal(bytes);
    }

    private static async Task VerifyStoreAsync(Func<IFinancialImportStore> open)
    {
        var account = Sha256Digest.ComputeUtf8("account");
        var first = open();
        var source = "source"u8.ToArray();
        var digest = await first.RetainAsync(account, source, default);
        (await first.PublishAsync(account, 0, "first"u8.ToArray(), default)).Should().BeTrue();
        var other = open();
        (await other.EvidenceAsync(account, digest, default)).Should().Equal(source);
        var writes = await Task.WhenAll(
            first.PublishAsync(account, 1, "left"u8.ToArray(), default),
            other.PublishAsync(account, 1, "right"u8.ToArray(), default));
        writes.Count(written => written).Should().Be(1);
        (await open().ReadAsync(account, default))!.Revision.Should().Be(2);
        (await first.ReadAsync(Sha256Digest.ComputeUtf8("other account"), default)).Should().BeNull();
        (await other.RetainAsync(account, source, default)).Should().Be(digest);
        await Assert.ThrowsAsync<ArgumentException>(() => first.EvidenceAsync(account, "../foreign", default));
    }

    [Fact]
    public async Task BatchCreationAndCancellationReauthorizeCheckVersionAndRetainHistoryAcrossRestarts()
    {
        var store = new FileFinancialImportStore(_root);
        FinancialImportBatchService Open() => OpenBatch(store);
        var id = Guid.NewGuid();
        var batch = await Open().CreateAsync(_subject, id, null, "operator");
        (await Open().CreateAsync(_subject, id, null, "operator")).Version.Should().Be(1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().CreateAsync(_subject, Guid.NewGuid(), null, "operator"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Open().CancelAsync(_subject with { TenantId = "other" }, id, batch.Version, "operator"));
        _authority.Bound = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Open().CancelAsync(_subject, id, batch.Version, "operator"));
        _authority.Bound = true;
        var cancelled = await Open().CancelAsync(_subject, id, batch.Version, "operator");
        cancelled.Status.Should().Be(FinancialBatchStatus.Cancelled);
        cancelled.History.Select(h => h.Action).Should().Equal("Create", "Cancel");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().CancelAsync(_subject, id, batch.Version, "operator"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().CancelAsync(_subject, id, cancelled.Version, "operator"));
        await Open().CreateAsync(_subject, Guid.NewGuid(), null, "operator");
        (await FinancialImportBatchService.ReadAsync(store, _subject.AccountKey, default)).Batches.Should().HaveCount(2);
    }

    [Fact]
    public async Task CorruptSourceOrJournalIsNeverAcceptedAsEmpty()
    {
        var store = new FileFinancialImportStore(_root);
        var digest = await store.RetainAsync(_subject.AccountKey, "protected"u8.ToArray(), default);
        var directory = Path.Combine(_root, "reconciliation", "financial-imports", _subject.AccountKey);
        await File.WriteAllTextAsync(Path.Combine(directory, digest), "changed");
        await Assert.ThrowsAsync<InvalidDataException>(() => store.EvidenceAsync(_subject.AccountKey, digest, default));
        await File.WriteAllTextAsync(Path.Combine(directory, "journal"), "partial");
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadAsync(_subject.AccountKey, default));
    }
}
