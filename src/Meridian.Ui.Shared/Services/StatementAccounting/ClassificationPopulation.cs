using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Services;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Storage.Ledger;

namespace Meridian.Ui.Shared.Services;

internal sealed record ClassificationPopulation(
    ClassificationHistory History,
    LedgerBookRecord Book,
    LedgerAccountingPeriod Period,
    IReadOnlyList<AcceptedFinancialTransaction> Transactions,
    int UnenrolledFiles,
    bool IncludesLegacy,
    IReadOnlyList<string> CoverageIssues,
    Guid? OrganizationId = null)
{
    internal ClassificationSubject Subject => History.Subject;
    internal bool Open => Period.Status == "Open";

    internal TransactionClassifier Classifier => new(History, Period.PeriodId, Book.BaseCurrency, Book.AccountingPolicyId);

    internal AcceptedFinancialTransaction Current(string economicId, string revisionId)
    {
        var source = Transactions.SingleOrDefault(s => s.EconomicId == economicId && s.RevisionId == revisionId)
            ?? throw new InvalidOperationException("The selected financial event changed or left this population. Refresh and review it.");
        return source;
    }
}

internal interface IClassificationPopulationSource
{
    Task<ClassificationPopulation> LoadAsync(ClassificationSubject subject, Guid periodId, CancellationToken ct);
}

/// <summary>
/// Builds a scoped population exclusively from accepted batches and verified, completed statement runs.
/// Legacy file enrollment is explicit. It stays in force even if every rule is subsequently retired.
/// </summary>
internal sealed class ClassificationPopulationSource(
    IClassificationStore store, ICloseReadinessSubjectSource subjects, IFundProfileTenancyRegistry tenancy,
    ILedgerJournalStore ledger, IStatementReconciliationIntakeAuthority authority,
    ICanonicalStatementStore canonical, IStatementRunMatchArtifactStore matches, IStatementRunRecoveryRepository recovery,
    StatementCanonicalEvidenceReader evidence, IAcceptedFinancialPopulationReader? batches = null,
    IFundStructureService? structures = null)
    : IClassificationPopulationSource
{
    private static bool Required(CanonicalStatementImport import) =>
        import.MappingProfileId == StatementBuiltInProfiles.ClassifiedCsvV1ProfileId ||
        import.ExecutedMappingFingerprint == StatementBuiltInProfiles.ClassifiedCsvV1Fingerprint;

    public async Task<ClassificationPopulation> LoadAsync(ClassificationSubject subject, Guid periodId, CancellationToken ct)
    {
        var scope = subject.ForPeriod(periodId);
        var owner = await tenancy.ResolveAsync(subject.FundProfileId, ct).ConfigureAwait(false);
        if (owner is null || owner.FundProfileId != subject.FundProfileId || !owner.IsHeldBy(subject.TenantId) || string.IsNullOrWhiteSpace(owner.CompanyId) ||
            !string.Equals(owner.CompanyId, subject.CompanyId, StringComparison.OrdinalIgnoreCase) ||
            await subjects.GetSubjectAsync(scope, ct).ConfigureAwait(false) is not { Status: "Ready" } valid || valid.Scope != scope)
            throw new UnauthorizedAccessException("The selected ledger account is unavailable.");
        subject = subject with { TenantId = owner.TenantId, CompanyId = owner.CompanyId };
        var book = await ledger.GetLedgerBookAsync(subject.LedgerBookId, ct).ConfigureAwait(false);
        var period = await ledger.GetPeriodAsync(periodId, ct).ConfigureAwait(false);
        if (book is null || period is null || book.LedgerBookId != subject.LedgerBookId ||
            book.FundProfileId != subject.FundProfileId || period.LedgerBookId != subject.LedgerBookId ||
            period.PeriodId != periodId)
            throw new UnauthorizedAccessException("The selected ledger period is unavailable.");

        var history = await store.ReadAsync(subject, ct).ConfigureAwait(false);
        var rows = new Dictionary<string, AcceptedFinancialTransaction>(StringComparer.Ordinal);
        var issues = new List<string>();
        if (batches is null)
            throw new InvalidOperationException("The accepted batch authority is unavailable.");
        var accepted = await batches.ReadAcceptedAsync(subject.TenantId, subject.CompanyId, scope, ct).ConfigureAwait(false);
        foreach (var source in accepted)
            Add(source);

        var includeLegacy = history.Changes.Any(c => c.EnrolledPeriod == periodId);
        var unenrolled = 0;
        var statementScope = new StatementAccountingScope(book.FundProfileId, book.LedgerBookId, periodId, period.EndDate);
        var imports = await canonical.ListImportsAsync(ct).ConfigureAwait(false);
        foreach (var import in imports.Where(i => i.AccountingScope == statementScope &&
            Guid.TryParse(i.FundAccountId, out var account) && account == subject.FundAccountId)
            .OrderBy(i => i.ImportId, StringComparer.Ordinal))
        {
            var artifact = await evidence.ReadImportAsync(import, ct).ConfigureAwait(false);
            if (Required(import) && (artifact?.ConnectorId != CsvStatementConnector.ConnectorId ||
                artifact.ProfileId != StatementBuiltInProfiles.ClassifiedCsvV1ProfileId))
            {
                issues.Add($"Incomplete retained import {import.ImportId}.");
                continue;
            }
            if (artifact?.ConnectorId == "financial-batch-v1")
            {
                // A retained connector artifact is not proof that batch admission committed.
                continue;
            }
            if (!includeLegacy && !Required(import) &&
                artifact?.ProfileId != StatementBuiltInProfiles.ClassifiedCsvV1ProfileId)
            {
                unenrolled++;
                continue;
            }
            var retained = await canonical.GetImportAsync(import.ImportId, ct).ConfigureAwait(false);
            var checkpoint = await recovery.GetAsync(import.ImportId, ct).ConfigureAwait(false);
            var match = await matches.GetAsync(import.ImportId, ct).ConfigureAwait(false);
            if (artifact is null || retained?.Import != import || checkpoint is null || match is null ||
                !checkpoint.VerifiesCompletion(retained, match))
            {
                issues.Add($"Incomplete retained import {import.ImportId}.");
                continue;
            }
            var authorized = await authority.ResolveAccountingScopeAsync(new(subject.TenantId, subject.CompanyId,
                import.FundAccountId, import.ExternalAccountId, import.SourceInstitution,
                import.StatementPeriodStart, import.StatementPeriodEnd, statementScope)
            { AllowClosedPeriodForRetainedWorkflow = true }, ct)
                .ConfigureAwait(false);
            if (authorized != statementScope)
                throw new UnauthorizedAccessException("Statement ownership changed.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < artifact.Records.Count; i++)
            {
                var record = artifact.Records[i];
                if (!StatementTransactionLineage.IsActivity(record.Kind))
                    continue;
                if (!string.Equals(record.Account.Trim(), import.ExternalAccountId.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add($"Conflicting account evidence in {import.ImportId}.");
                    continue;
                }
                var id = FinancialEventIdentity.ProviderKey(subject.TenantId, subject.CompanyId, subject.FundAccountId,
                    import.SourceInstitution, record) ?? "row-" + Sha256Digest.ComputeUtf8(FormattableString.Invariant($"{import.ImportId}|{i}"));
                if (!seen.Add(id))
                    issues.Add($"An event appears more than once in {import.ImportId}. Resolve it in the import workflow.");
                Add(new(id, FinancialEventIdentity.Revision(record), import.ImportId, import.SourceInstitution, Guid.Empty, record));
            }
        }
        if (history.Changes.Any(c => c.Claim is { } claim && claim.PeriodId == periodId && !rows.ContainsKey(claim.Source.EconomicId)))
            issues.Add("A reserved or posted activity is missing from the accepted evidence. Review the original journal.");
        if (history.Changes.Any(c => c.Review is { } review && review.PeriodId == periodId && !rows.ContainsKey(review.Source.EconomicId)))
            issues.Add("Reviewed activity is missing from the accepted evidence. Restore its source or resolve the correction.");

        // Resolve the same organization as the certified period-end source. Never infer it
        // from the tenant, company, broker or a dimension supplied in the import.
        Guid? organizationId = null;
        if (rows.Count > 0 && structures is not null)
        {
            var cutoff = new DateTimeOffset(period.EndDate.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc));
            var graph = await structures.GetOrganizationStructureAsync(
                new OrganizationStructureQuery(ActiveOnly: true, AsOf: cutoff), ct).ConfigureAwait(false);
            var organization = LedgerReportingAuthoritativeSource.ResolveOrganization(graph, book.FundStructureNodeId);
            if (!string.Equals(organization.BaseCurrency, book.BaseCurrency, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The ledger book and reporting organization have different base currencies.");
            organizationId = organization.OrganizationId;
        }

        return new(history, book, period, rows.Values.OrderBy(s => s.Record.TradeDate)
            .ThenBy(s => s.EconomicId, StringComparer.Ordinal).ToArray(), unenrolled, includeLegacy, issues.Distinct().ToArray(), organizationId);

        void Add(AcceptedFinancialTransaction source)
        {
            if (source.Record.TradeDate < period.StartDate || source.Record.TradeDate > period.EndDate)
                issues.Add($"Event {source.EconomicId} falls outside the accounting period.");
            if (!rows.TryAdd(source.EconomicId, source))
            {
                var prior = rows[source.EconomicId];
                // Admission explicitly reconciles newer provider revisions with preceding files.
                if (prior.BatchId != Guid.Empty && source.BatchId == Guid.Empty)
                    return;
                if (!TransactionClassifier.SameRevision(prior, source))
                    issues.Add($"Conflicting retained revisions for {source.EconomicId}. Resolve the source correction.");
            }
        }
    }
}
