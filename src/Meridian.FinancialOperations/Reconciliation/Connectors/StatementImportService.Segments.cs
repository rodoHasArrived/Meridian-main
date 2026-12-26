namespace Meridian.FinancialOperations.Reconciliation.Connectors;

public sealed partial class StatementImportService
{
    internal StatementIngressLimits Limits => _ingressLimits;

    /// <summary>
    /// Stage through the same connector, account, currency and envelope gates used by
    /// the whole-period import. Only this call uses a segment's own declared dates.
    /// </summary>
    internal async Task<StatementParseResult> ParseSegmentAsync(StatementImportCommitRequest request,
        CancellationToken ct)
    {
        NormalizeSourceKind(request.SourceKind);
        await ValidateRetentionScopeAsync(request, ct).ConfigureAwait(false);
        var (connector, issue) = ResolveConnector(request.Document, request.ConnectorId);
        if (connector is null)
            throw new InvalidDataException(Describe(issue!));

        EnsureParsedAccountAuthority(request.Document, null, request.ExternalAccountId);
        var parse = RequireCurrencyEvidence(await connector.ParseAsync(
            request.Document with { ExternalAccountId = request.ExternalAccountId }, ct).ConfigureAwait(false));
        if (parse.TotalRetainedRows > _ingressLimits.MaxRecords)
            throw new InvalidDataException(Describe(_ingressLimits.TooManyRecords()));
        if (parse.HasErrors)
            throw new InvalidDataException(Describe(parse.Issues.First(i =>
                string.Equals(i.Severity, StatementParseIssue.ErrorSeverity, StringComparison.OrdinalIgnoreCase))));
        if (parse.Records.Count == 0)
            throw new InvalidDataException(Describe(EmptyStatementIssue()));
        EnsureParsedAccountAuthority(request.Document, parse, request.ExternalAccountId);
        EnsureSelectedStatementPeriod(request, parse);
        if (parse.BankStatement is not null)
            throw new InvalidDataException("Use the bank statement review workflow for this mapping. Bank publication requires its own row approvals.");
        if (parse.Records.Any(r => r.TradeDate < request.PeriodStart || r.TradeDate > request.PeriodEnd)
            || (parse.ReportedStart is { } start && start != request.PeriodStart)
            || (parse.ReportedEnd is { } end && end != request.PeriodEnd))
            throw new InvalidDataException("The source or one of its rows is outside the declared segment dates.");
        if (parse.ActivityCursors?.Any(c => !c.IsComplete || c.PageCount <= 0 || c.SourceRecordCount < 0) == true)
            throw new InvalidDataException("The provider did not complete every activity page. Retry the whole segment.");
        var profile = await catalog.FindAsync(parse.ProfileId, ct).ConfigureAwait(false);
        if (profile is not null && StatementMappingProfileCatalog.CheckDrift(profile, parse.Fingerprint) is { } drift)
            throw new InvalidDataException(Describe(drift));
        return parse;
    }
}
