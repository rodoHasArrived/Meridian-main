namespace Meridian.FinancialOperations.Reconciliation.Connectors;

public sealed partial class StatementImportService
{
    /// <summary>
    /// Classifies every row of a statement delivery against the activity already retained for the
    /// fund account and external account: new, repeat, revision, reverted, unidentified, or
    /// conflicting inside the file. Read-only: nothing is retained, committed or posted.
    /// </summary>
    /// <remarks>
    /// The delivery is parsed through the same connector, size, record, account-scope and currency
    /// gates as preview and commit. A delivery that would fail those gates fails here too, so the
    /// lineage never describes rows that could not be imported.
    /// </remarks>
    public async Task<StatementTransactionLineageReport> PreviewLineageAsync(
        StatementSourceDocument document,
        string? connectorId,
        string fundAccountId,
        string externalAccountId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(fundAccountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(externalAccountId);
        if (document.Content.Length > _ingressLimits.MaxDocumentBytes)
            throw new InvalidDataException(Describe(_ingressLimits.DocumentTooLarge(document.Content.Length)));

        EnsureParsedAccountAuthority(document, parse: null, externalAccountId);
        var scoped = document with { ExternalAccountId = externalAccountId.Trim() };
        var (connector, issue) = ResolveConnector(scoped, connectorId);
        if (connector is null)
            throw new InvalidDataException(Describe(issue!));

        var parse = await connector.ParseAsync(scoped, ct).ConfigureAwait(false);
        if (parse.TotalRetainedRows > _ingressLimits.MaxRecords)
            throw new InvalidDataException(Describe(_ingressLimits.TooManyRecords()));
        parse = RequireCurrencyEvidence(parse);
        if (parse.HasErrors)
        {
            throw new InvalidDataException(string.Join(" ", parse.Issues
                .Where(static item => item.Severity == StatementParseIssue.ErrorSeverity)
                .Select(Describe)));
        }

        if (parse.Records.Count == 0)
            throw new InvalidDataException(Describe(EmptyStatementIssue()));
        EnsureParsedAccountAuthority(scoped, parse, externalAccountId);

        var prior = await ReadRetainedDeliveriesAsync(fundAccountId, ct).ConfigureAwait(false);
        return StatementTransactionLineage.Classify(fundAccountId, externalAccountId, prior, parse.Records);
    }

    /// <summary>
    /// Every retained version of every identified transaction of the fund account and external
    /// account, oldest delivery first. Read-only.
    /// </summary>
    public async Task<StatementTransactionHistory> GetTransactionHistoryAsync(
        string fundAccountId,
        string externalAccountId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fundAccountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(externalAccountId);
        var prior = await ReadRetainedDeliveriesAsync(fundAccountId, ct).ConfigureAwait(false);
        return StatementTransactionLineage.BuildHistory(
            fundAccountId,
            externalAccountId,
            prior.Where(delivery => delivery.Records.Any(record => AccountsMatch(record.Account, externalAccountId))));
    }

    /// <summary>
    /// Retained deliveries imported for the fund account. Evidence retained for another fund
    /// account is never read into this account's lineage, even when the bytes were identical.
    /// </summary>
    private async Task<IReadOnlyList<StatementLineageDelivery>> ReadRetainedDeliveriesAsync(
        string fundAccountId,
        CancellationToken ct)
    {
        var envelopes = await _evidenceReader.ListAsync(ct).ConfigureAwait(false);
        return envelopes
            .Where(envelope => AccountsMatch(envelope.Artifact.FundAccountId, fundAccountId))
            .Select(static envelope => new StatementLineageDelivery(
                envelope.RelativePath,
                envelope.Artifact.RetainedAtUtc,
                envelope.Artifact.ConnectorId,
                envelope.Artifact.Records ?? []))
            .ToArray();
    }
}
