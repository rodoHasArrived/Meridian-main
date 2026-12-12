using System.Text;
using System.Text.Json;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Archival;
using Meridian.Storage.DirectLending;

namespace Meridian.Application.DirectLending;

/// <summary>
/// Adapts the statement state machine to the same PostgreSQL authority as the loan commands.
/// The snapshot, committed receipts and report inventory must all describe the same history.
/// A local file is only an offline migration source, never a fallback on database failure.
/// </summary>
public sealed class PostgresServicerStatementBatchStore(
    IServicerRemittanceStore database,
    string? legacyDirectory = null) : IServicerStatementBatchStore
{
    private const string DatabaseMarker = "meridian.servicer-postgres/v2";
    private readonly IServicerRemittanceStore _database = database ?? throw new ArgumentNullException(nameof(database));
    private readonly string? _path = legacyDirectory is null ? null
        : Path.Combine(Path.GetFullPath(legacyDirectory), FileServicerStatementBatchStore.FileName);

    public bool IsDurable => true;
    public bool IsPostgres => true;

    public async Task<ServicerStatementState> LoadAsync(CancellationToken ct = default)
    {
        var snapshot = await _database.LoadRemittanceStateAsync(ct).ConfigureAwait(false);
        var state = Decode(snapshot);
        RequireCoverage(snapshot, state);
        if (_path is not null)
            await CheckLocalAuthorityAsync(_path, state, ct).ConfigureAwait(false);
        return state;
    }

    public async Task<bool> TryCommitAsync(long expectedVersion, ServicerStatementState next,
        RemittanceReport? report = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        var current = await LoadAsync(ct).ConfigureAwait(false);
        if (current.Version != expectedVersion)
            return false;

        var advanced = ServicerStatementHistory.Advance(current, next);
        RequireCommitReceipts(advanced);
        var retainedIds = current.Batches.Select(record => record.Batch.BatchId).ToHashSet();
        var added = advanced.Batches.Where(record => !retainedIds.Contains(record.Batch.BatchId) &&
            record.Batch.Rows.Any(row => row.Kind != ServicerStatementKind.Position)).ToArray();
        if (added.Length != (report is null ? 0 : 1))
            throw new InvalidOperationException("Statement evidence and the transaction report must be committed together.");
        if (report is not null)
            ValidateReport(advanced, added[0], report);

        // A newly provisioned directory has no legacy history. Install the downgrade fence on
        // first mutation, never as a side effect of a preview or a list operation.
        if (_path is not null && !File.Exists(_path))
        {
            using var lease = FileServicerStatementBatchStore.AcquireLease(_path);
            await CheckLocalAuthorityAsync(_path, current, ct).ConfigureAwait(false);
            if (!File.Exists(_path))
                await FenceLocalAsync(_path, current.DatabaseCutoverSha256, ct).ConfigureAwait(false);
        }

        return await _database.TrySaveRemittanceStateAsync(expectedVersion, ServicerStatementHistory.Encode(advanced),
            advanced.ActiveClaims(), report, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Run after draining all legacy writers and verifying the source digest and scope. The
    /// tombstone precedes the database write so that a lost response cannot leave two writers.
    /// An interrupted cutover resumes only from the exact immutable backup.
    /// </summary>
    public async Task MigrateLegacyAsync(string expectedSha256, CancellationToken ct = default)
    {
        if (_path is null || !Sha256Digest.IsCanonical(expectedSha256))
            throw new ArgumentException("A source directory and canonical migration digest are required.");

        using var lease = FileServicerStatementBatchStore.AcquireLease(_path);
        var snapshot = await _database.LoadRemittanceStateAsync(ct).ConfigureAwait(false);
        var current = Decode(snapshot);
        var bytes = await File.ReadAllBytesAsync(_path, ct).ConfigureAwait(false);
        bool fenced = Encoding.UTF8.GetString(bytes) == Tombstone(expectedSha256);
        if (current.DatabaseCutoverSha256 == expectedSha256 && fenced)
        {
            RequireCoverage(snapshot, current);
            await CheckLocalAuthorityAsync(_path, current, ct).ConfigureAwait(false);
            var backup = await File.ReadAllBytesAsync(_path + ".backup-" + expectedSha256, ct).ConfigureAwait(false);
            if (Sha256Digest.Compute(backup) != expectedSha256)
                throw new InvalidDataException("The cutover backup failed verification.");
            return;
        }
        if (snapshot.Version != 0)
            throw new InvalidOperationException("The target already contains a different statement history.");

        if (fenced)
            bytes = await File.ReadAllBytesAsync(_path + ".backup-" + expectedSha256, ct).ConfigureAwait(false);

        var source = ServicerStatementHistory.Decode(bytes);
        if (source.DatabaseCutoverSha256 is not null || source.Reservations.Count != 0 ||
            source.Batches.Any(b => b.ApplyAttempts.Any(a => a.Claim is not null && a.Applied is null)))
            throw new InvalidOperationException("Reconcile pending reports and in-flight servicing claims before switching authorities.");
        if (!fenced)
        {
            string? marker = File.Exists(_path + ".initialized")
                ? await File.ReadAllTextAsync(_path + ".initialized", ct).ConfigureAwait(false) : null;
            if (marker != (source.IsLegacy ? null : FileServicerStatementBatchStore.LocalMarker) &&
                !(marker == DatabaseMarker && File.Exists(_path + ".backup-" + expectedSha256)))
                throw new InvalidDataException("Unexpected local migration status. Verify the source authority.");
        }

        var state = source with
        {
            Version = 1,
            IsLegacy = false,
            MigratedFromSha256 = source.IsLegacy ? expectedSha256 : source.MigratedFromSha256,
            DatabaseCutoverSha256 = expectedSha256
        };
        RequireCoverage(snapshot, state);
        var json = ServicerStatementHistory.Encode(state);
        await FileServicerStatementBatchStore.BackupAsync(_path, bytes, expectedSha256, ct).ConfigureAwait(false);
        if (!fenced)
            await FenceLocalAsync(_path, expectedSha256, ct).ConfigureAwait(false);

        if (!await _database.TrySaveRemittanceStateAsync(0, json, [], null, CancellationToken.None).ConfigureAwait(false))
            throw new InvalidOperationException("PostgreSQL statement history changed during the cutover. Reconcile before resuming.");
    }

    private static ServicerStatementState Decode(RemittanceSnapshot snapshot)
    {
        if (snapshot.Json is not null)
            return ServicerStatementHistory.Decode(Encoding.UTF8.GetBytes(snapshot.Json), snapshot);
        if (snapshot.Version != 0 || snapshot.Receipts.Count != 0)
            throw new InvalidDataException("PostgreSQL statement history is missing despite retained financial activity.");
        return ServicerStatementState.Empty;
    }

    private static void ValidateReport(ServicerStatementState state, ServicerStatementBatchRecord evidence, RemittanceReport report)
    {
        if (evidence.Batch.BatchId != report.Batch.ServicerReportBatchId ||
            evidence.Batch.RawPayloadHash != report.Batch.FileHash || report.Lines.Count != evidence.Batch.Rows.Count)
            throw new InvalidOperationException("A transaction report requires the exact new statement evidence.");

        for (int i = 0; i < report.Lines.Count; i++)
        {
            var line = report.Lines[i];
            var row = evidence.Batch.Rows[i];
            var sourceId = row.SourceEventId;
            if (row.Identity?.ReviewId is Guid reviewId)
            {
                var entry = state.Reviews.SingleOrDefault(c => c.Review.ReviewId == reviewId);
                if (entry is null || entry.ResultBatchId != evidence.Batch.BatchId)
                    throw new InvalidOperationException("Missing review evidence for the admitted transaction.");
                // A manual decision may prove a receipt without verifying the asserted provider ID.
                if (entry.Review.Proposed.Identity?.EventKey == null)
                    sourceId = null;
            }
            if (line.ServicerReportBatchId != report.Batch.ServicerReportBatchId || line.LoanId != row.LoanId ||
                evidence.Facilities.GetValueOrDefault(row.RowId)?.TransactionLineId != line.ServicerTransactionLineId ||
                line.GrossAmount != row.GrossAmount || line.PrincipalAmount != row.PrincipalAmount ||
                line.InterestAmount != row.InterestAmount || line.FeeAmount != row.FeeAmount ||
                line.PenaltyAmount != row.PenaltyAmount || line.Currency != row.Currency ||
                line.ExternalRef != row.ExternalRef || line.RawPayloadJson != row.RawPayloadJson ||
                line.ServicerTransactionId != sourceId || line.TransactionDate != row.EffectiveDate ||
                line.EffectiveDate != (row.EffectiveDate ?? row.StatementDate ?? evidence.Batch.StatementDate) ||
                line.SettlementDate != row.SettlementDate)
                throw new InvalidOperationException("The transaction line and the admitted statement must agree.");
        }
    }

    private static void RequireCommitReceipts(ServicerStatementState state)
    {
        var receipts = state.Receipts.ToDictionary(r => r.AttemptId);
        foreach (var attempt in state.Batches.SelectMany(b => b.ApplyAttempts))
        {
            if (attempt is { Claim: { } claim, Applied: true } &&
                (!receipts.TryGetValue(claim.AttemptId, out var receipt) || receipt.Fence != claim || receipt.EventId != attempt.EventId))
                throw new InvalidDataException("A completed remittance is missing its exact financial commit receipt.");
        }
    }

    private static void RequireCoverage(RemittanceSnapshot snapshot, ServicerStatementState state)
    {
        RequireCommitReceipts(state);
        if (snapshot.HasLegacyIntake)
            throw new InvalidDataException("Reconcile historical SQL servicer intake before enabling the remittance authority.");

        var represented = state.Batches
            .Where(b => b.Batch.Rows.Any(row => row.Kind is ServicerStatementKind.Remittance or ServicerStatementKind.Mixed))
            .Select(b => b.Batch.BatchId!.Value).ToHashSet();
        if (!represented.SetEquals(snapshot.TransactionReportIds))
            throw new InvalidDataException("Servicer transaction reports and retained history disagree. Reconcile the unlinked reports first.");

        // The original v1 file retained batch and row evidence but no SQL transaction line IDs.
        // Check its file hash and count. V2 admissions also require the exact reserved line IDs.
        foreach (var record in state.Batches.Where(record => represented.Contains(record.Batch.BatchId!.Value)))
        {
            var rows = record.Batch.Rows.Where(row => row.Kind != ServicerStatementKind.Position).ToArray();
            if (snapshot.TransactionReports is not { } reports || !reports.TryGetValue(record.Batch.BatchId!.Value, out var report) ||
                report.FileHash != record.Batch.RawPayloadHash || report.TransactionLineIds.Count != rows.Length ||
                report.TransactionLineIds.Contains(Guid.Empty) || report.TransactionLineIds.Distinct().Count() != rows.Length ||
                record.ImportOperationId != null && !report.TransactionLineIds.ToHashSet()
                    .SetEquals(rows.Select(row => record.Facilities.GetValueOrDefault(row.RowId)?.TransactionLineId ?? Guid.Empty)))
                throw new InvalidDataException("Servicer report hash, row count or retained transaction IDs do not match.");
        }
    }

    private static async Task CheckLocalAuthorityAsync(string path, ServicerStatementState state, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            if (File.Exists(path + ".initialized"))
                throw new InvalidDataException("The local statement cutover marker is missing.");
            return;
        }

        if (await File.ReadAllTextAsync(path, ct).ConfigureAwait(false) != Tombstone(state.DatabaseCutoverSha256) ||
            !File.Exists(path + ".initialized") || await File.ReadAllTextAsync(path + ".initialized", ct).ConfigureAwait(false) != DatabaseMarker)
            throw new InvalidDataException("Local statement history requires an explicit, verified PostgreSQL cutover.");
    }

    private static async Task FenceLocalAsync(string path, string? digest, CancellationToken ct)
    {
        await AtomicFileWriter.WriteAsync(path + ".initialized", DatabaseMarker, ct).ConfigureAwait(false);
        await AtomicFileWriter.WriteAsync(path, Tombstone(digest), ct).ConfigureAwait(false);
    }

    private static string Tombstone(string? digest) => JsonSerializer.Serialize<object?[]>(["meridian.servicer-postgres", 2, digest]);
}
