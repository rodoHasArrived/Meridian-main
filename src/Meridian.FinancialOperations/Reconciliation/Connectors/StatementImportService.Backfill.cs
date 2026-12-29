namespace Meridian.FinancialOperations.Reconciliation.Connectors;

public sealed partial class StatementImportService
{
    internal const string BackfillActor = "statement-coverage-backfill";

    // Serialize the population check and import across runners and manual uploads sharing this root.
    // The lease is exclusive, so a concurrent import for the same account waits for the holder to
    // finish instead of failing on the sharing violation.
    private static readonly TimeSpan AccountLeaseWaitLimit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AccountLeaseRetryDelay = TimeSpan.FromMilliseconds(50);

    private async Task<FileStream?> AcquireAccountLeaseAsync(string fundAccountId, CancellationToken ct)
    {
        if (!Guid.TryParse(fundAccountId, out var account))
            return null;
        var directory = _retainedPathGuard.ResolvePath("reconciliation", "statement-import-locks");
        Directory.CreateDirectory(directory);
        var path = _retainedPathGuard.ResolvePath("reconciliation", "statement-import-locks", $"{account:N}.lock");
        var deadline = DateTimeOffset.UtcNow + AccountLeaseWaitLimit;
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(AccountLeaseRetryDelay, ct).ConfigureAwait(false);
            }
        }
    }

    // The reporting workflow owns whole-period documents. Never trim a provider document
    // into a synthetic statement or let a changed envelope bypass event identity.
    // Returns the retained run an exact replay resolves to, or null for a new delivery.
    private async Task<string?> ValidateBackfillAsync(StatementImportCommitRequest request, StatementParseResult parse,
        string canonicalHash, CancellationToken ct)
    {
        if (parse.HasErrors || parse.TotalRetainedRows > _ingressLimits.MaxRecords ||
            parse.ActivityCursors is not { Count: > 0 } cursors || cursors.Any(c => !c.IsComplete || c.PageCount <= 0))
            throw new InvalidDataException("A complete paged delivery is required for activity backfill.");

        if (parse.ConnectorId is IbFlex.IbFlexStatementConnector.ConnectorId or Alpaca.AlpacaActivityStatementConnector.ConnectorId &&
            (parse.ReportedStart != request.PeriodStart || parse.ReportedEnd != request.PeriodEnd))
            throw new InvalidDataException("Provider report dates do not match the requested period.");
        var incoming = ActivityIdentities(parse.Records);
        if (incoming.Count == 0 || parse.Records.Any(r => r.TradeDate < request.PeriodStart || r.TradeDate > request.PeriodEnd))
            throw new InvalidDataException("Backfill must contain activity in the requested window.");
        var reader = new StatementCanonicalEvidenceReader(dataRoot);
        var accountImports = (await workflow.ListImportsAsync(ct).ConfigureAwait(false))
            .Where(retained => Guid.TryParse(retained.FundAccountId, out var account) && account == Guid.Parse(request.FundAccountId))
            .ToArray();

        // An exact replay resolves to the retained run. Settle it before reading other retained imports
        // so unrelated history cannot turn an idempotent replay into a failure. Identity is the canonical
        // rendering, not the raw bytes: a provider envelope (such as Alpaca's retrieval timestamp) changes
        // on every fetch of the same activity population.
        // A run that was compared is preferred over one that stopped with the same population.
        string? stopped = null;
        foreach (var replay in accountImports.Where(retained => retained.FundAccountId == request.FundAccountId
                && retained.AccountingScope == request.AccountingScope && retained.StatementPeriodStart == request.PeriodStart
                && retained.StatementPeriodEnd == request.PeriodEnd
                && string.Equals(retained.CanonicalArtifactHash, canonicalHash, StringComparison.OrdinalIgnoreCase)))
        {
            if (!await workflow.IsIncompleteAsync(replay.ImportId, ct).ConfigureAwait(false))
                return replay.ImportId;
            stopped ??= replay.ImportId;
        }
        if (stopped is not null)
            return stopped;

        // Only retained imports whose period overlaps the backfill window can hold the same activity.
        // Reading identities from unrelated periods would let one legacy import without provider
        // identifiers block every backfill for the account.
        foreach (var retained in accountImports.Where(retained =>
            retained.StatementPeriodStart <= request.PeriodEnd && retained.StatementPeriodEnd >= request.PeriodStart))
        {
            var prior = await reader.ReadImportAsync(retained, ct).ConfigureAwait(false)
                ?? throw new InvalidDataException("Cannot verify the retained activity population.");
            if (incoming.Overlaps(ActivityIdentities(prior.Records)))
                throw new InvalidDataException("Backfill overlaps retained source activity. Reconcile the original run.");
        }
        return null;
    }

    internal static HashSet<string> ActivityIdentities(IReadOnlyList<StatementCanonicalRecord> records)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            if (record.Kind is StatementRecordKind.Position or StatementRecordKind.CashBalance)
                continue;
            var id = record.ExternalTransactionId?.Trim();
            if (string.IsNullOrWhiteSpace(id) || id.StartsWith("alpaca:", StringComparison.OrdinalIgnoreCase)
                || id.StartsWith("ib-flex:", StringComparison.OrdinalIgnoreCase) || !ids.Add(id))
                throw new InvalidDataException("Backfill requires unique provider activity identifiers.");
        }
        return ids;
    }
}
