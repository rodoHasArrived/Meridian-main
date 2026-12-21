namespace Meridian.FinancialOperations.Reconciliation.Connectors;

public sealed partial class StatementImportService
{
    internal const string BackfillActor = "statement-coverage-backfill";

    // Serialize the population check and import across runners and manual uploads sharing this root.
    private FileStream? AcquireAccountLease(string fundAccountId)
    {
        if (!Guid.TryParse(fundAccountId, out var account))
            return null;
        var directory = _retainedPathGuard.ResolvePath("reconciliation", "statement-import-locks");
        Directory.CreateDirectory(directory);
        var path = _retainedPathGuard.ResolvePath("reconciliation", "statement-import-locks", $"{account:N}.lock");
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    // The reporting workflow owns whole-period documents. Never trim a provider document
    // into a synthetic statement or let a changed envelope bypass event identity.
    private async Task ValidateBackfillAsync(StatementImportCommitRequest request, StatementParseResult parse,
        string rawHash, string canonicalHash, CancellationToken ct)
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

        // An exact replay is handled by the compatible duplicate keys in CommitAsync. Settle it before
        // reading other retained imports so unrelated history cannot turn an idempotent replay into a failure.
        if (accountImports.Any(retained => retained.FundAccountId == request.FundAccountId
                && retained.AccountingScope == request.AccountingScope && retained.StatementPeriodStart == request.PeriodStart
                && retained.StatementPeriodEnd == request.PeriodEnd
                && string.Equals(retained.SourceFileHash, rawHash, StringComparison.OrdinalIgnoreCase)
                && string.Equals(retained.CanonicalArtifactHash, canonicalHash, StringComparison.OrdinalIgnoreCase)))
            return;

        foreach (var retained in accountImports)
        {
            var prior = await reader.ReadImportAsync(retained, ct).ConfigureAwait(false);
            if (prior == null)
            {
                if (retained.StatementPeriodStart <= request.PeriodEnd && retained.StatementPeriodEnd >= request.PeriodStart)
                    throw new InvalidDataException("Cannot verify the retained activity population.");
                continue;
            }
            if (incoming.Overlaps(ActivityIdentities(prior.Records)))
                throw new InvalidDataException("Backfill overlaps retained source activity. Reconcile the original run.");
        }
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
