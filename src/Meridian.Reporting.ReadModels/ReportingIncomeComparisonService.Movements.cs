using System.Globalization;
using System.Text.Json;
using Meridian.Ledger;
using Meridian.Reporting;

namespace Meridian.Ui.Shared.Services;

public sealed partial class ReportingIncomeComparisonService
{
    public Task<IReadOnlyList<ReportingIncomeComparisonRunDto>> ListMovementCandidatesAsync(
        ReportAccessQueryContext access, CancellationToken ct = default) =>
        ListCandidatesCoreAsync(access, manifest => string.Equals(manifest.TemplateId,
            DefaultReportingTemplateCatalog.FinancialStatementControlTemplateId, StringComparison.OrdinalIgnoreCase)
            && manifest.AuthoritativeSource?.LedgerPopulation is not null, ct);

    public Task<IReadOnlyList<ReportingIncomeComparisonRunDto>> ListJournalCandidatesAsync(
        Guid ledgerBookId, Guid periodId, Guid journalEntryId, ReportAccessQueryContext access, CancellationToken ct = default)
    {
        if (ledgerBookId == Guid.Empty || periodId == Guid.Empty || journalEntryId == Guid.Empty)
            throw new ArgumentException("Select the posted journal, ledger book and original period.");
        return ListCandidatesCoreAsync(access, manifest =>
        {
            if (!string.Equals(manifest.TemplateId, DefaultReportingTemplateCatalog.FinancialStatementControlTemplateId,
                    StringComparison.OrdinalIgnoreCase)
                || manifest.AuthoritativeSource is not { LedgerPopulation: not null } source
                || !Guid.TryParse(source.LedgerBookId, out var book) || book != ledgerBookId
                || !Guid.TryParse(source.AccountingPeriodId, out var period) || period != periodId)
                return false;
            var retained = ReportingLedgerPopulationSnapshot.ReadCertified(manifest);
            return retained.Scope.LedgerBookId == ledgerBookId && retained.Scope.PeriodId == periodId
                && retained.Journals.Any(item => item.PeriodId == periodId && item.Entry.JournalEntryId == journalEntryId
                    && item.Entry.Lines.All(line => LedgerDimensionScope.Matches(line.Dimensions, retained.Request.LineDimensions)));
        }, ct);
    }

    public IReadOnlyList<FinancialMovementMeasureDto> ListMovementMeasures(
        string baselineRunId, string currentRunId, ReportAccessQueryContext access)
    {
        RequireBound(access);
        var baseline = AuthorizedManifest(baselineRunId, access);
        var current = AuthorizedManifest(currentRunId, access);
        if (baseline.RunId == current.RunId)
            throw new ArgumentException("Choose two different retained report runs.");
        var prior = new StatementMovementProjector(baseline).Measures
            .Select(row => (row.Statement, row.RowKey, row.Measure)).ToHashSet();
        return new StatementMovementProjector(current).Measures
            .Where(row => prior.Contains((row.Statement, row.RowKey, row.Measure))).ToArray();
    }

    public async Task<FinancialMovementComparisonDto> CreateMovementAsync(
        FinancialMovementRequestDto request, ReportAccessQueryContext access, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireBound(access);
        var baseline = ReportingIncomeComparisonEngine.Clone(AuthorizedManifest(request.BaselineRunId, access));
        var current = ReportingIncomeComparisonEngine.Clone(AuthorizedManifest(request.CurrentRunId, access));
        if (baseline.RunId == current.RunId)
            throw new ArgumentException("Choose two different retained report runs.");
        var reviewed = await GovernedAsync(access.TenantId!, [baseline.RunId, current.RunId], ct).ConfigureAwait(false);
        var prior = new StatementMovementProjector(baseline).Project(request,
            ReportingIncomeComparisonEngine.Describe(baseline, reviewed.GetValueOrDefault(baseline.RunId)), ct);
        var next = new StatementMovementProjector(current).Project(request,
            ReportingIncomeComparisonEngine.Describe(current, reviewed.GetValueOrDefault(current.RunId)), ct);
        var result = FinancialMovementComparisonEngine.Compare(prior, next, DateTimeOffset.UtcNow);
        var retained = new RetainedFinancialMovementComparison(result.ExplanationVersion, baseline, current, result);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(retained, RetentionJson.RetainedFinancialMovementComparison);
        var hash = await StoreArtifactAsync(bytes, access, ct).ConfigureAwait(false);
        // Read the exact bytes back before issuing a receipt. No active ledger or mutable run
        // is queried to construct a previously retained explanation.
        _ = await ReadArtifactAsync(hash, access, ct).ConfigureAwait(false);
        return result with { ComparisonId = hash };
    }

    public async Task<FinancialMovementComparisonDto> GetMovementAsync(
        string id, ReportAccessQueryContext access, CancellationToken ct = default)
        => (await ReadMovementAsync(id, access, ct).ConfigureAwait(false)).Comparison;

    public async Task<FinancialMovementSupportDto> GetMovementSupportAsync(
        string id, string contributionId, ReportAccessQueryContext access, CancellationToken ct = default)
    {
        var retained = await ReadMovementAsync(id, access, ct).ConfigureAwait(false);
        var part = retained.Comparison.Contributions.SingleOrDefault(part => part.ContributionId == contributionId)
            ?? throw new KeyNotFoundException("The retained movement contribution was not found.");
        var manifest = part.SourceRunId == retained.BaselineManifest.RunId
            ? retained.BaselineManifest : retained.CurrentManifest;
        var snapshot = ReportingLedgerPopulationSnapshot.ReadCertified(manifest);
        var record = snapshot.Journals.Single(journal => journal.Entry.JournalEntryId == part.JournalEntryId);
        var lines = record.Entry.Lines.ToDictionary(line => line.EntryId);
        var references = record.Entry.Metadata.EvidenceReferences.Select(reference => reference.EvidenceId)
            .Append(manifest.AuthoritativeSource!.CheckpointId).Distinct(StringComparer.Ordinal).ToArray();
        return new(id, part, part.LedgerEntryIds.Select(key => Row(lines[key])).ToArray(), references);

        IReadOnlyDictionary<string, string> Row(LedgerEntry line)
        {
            // Current-period dataset rows omit opening postings. Use the actual frozen journal
            // even for entries preceding the period, with original transaction-currency evidence.
            var row = new Dictionary<string, string>
            {
                ["journalEntryId"] = line.JournalEntryId.ToString("D"),
                ["entryId"] = line.EntryId.ToString("D"),
                ["periodId"] = record.PeriodId.ToString("D"),
                ["timestampUtc"] = line.Timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                ["description"] = line.Description,
                ["account"] = line.Account.ToString(),
                ["debit"] = ReportingIncomeDecimalJsonConverter.Format(line.Debit),
                ["credit"] = ReportingIncomeDecimalJsonConverter.Format(line.Credit),
                ["currency"] = snapshot.Request.BaseCurrency,
                ["postingKind"] = record.PostingKind.ToString(),
                ["accountingPolicy"] = record.AccountingPolicyId,
                ["policyVersion"] = record.AccountingPolicyVersion
            };
            if ((line.Dimensions?.InstrumentId ?? record.Entry.Metadata.SecurityId) is { } security)
                row["securityId"] = security.ToString("D");
            if (line.Dimensions?.TaxLotId is { } lot)
                row["taxLotId"] = lot;
            if (line.Dimensions?.InvestorId is { } investor)
                row["investorId"] = investor;
            if (line.Currency is { } currency)
            {
                row["transactionCurrency"] = currency.TransactionCurrency;
                row["transactionDebit"] = ReportingIncomeDecimalJsonConverter.Format(currency.TransactionDebit);
                row["transactionCredit"] = ReportingIncomeDecimalJsonConverter.Format(currency.TransactionCredit);
                row["fxRateToFunctional"] = ReportingIncomeDecimalJsonConverter.Format(currency.FxRateToFunctional);
            }
            return row;
        }
    }

    private async Task<RetainedFinancialMovementComparison> ReadMovementAsync(
        string id, ReportAccessQueryContext access, CancellationToken ct)
    {
        var bytes = await ReadArtifactAsync(id, access, ct).ConfigureAwait(false);
        RetainedFinancialMovementComparison? retained;
        try
        {
            retained = JsonSerializer.Deserialize(bytes, RetentionJson.RetainedFinancialMovementComparison);
        }
        catch (JsonException)
        {
            throw new KeyNotFoundException("The artifact is not a retained financial movement.");
        }
        if (retained?.Format != FinancialMovementComparisonEngine.ExplanationVersion
            || retained.BaselineManifest is not { } baseline || retained.CurrentManifest is not { } current
            || retained.Comparison is not { Measure: { } measure } comparison
            || comparison.ExplanationVersion != retained.Format
            || comparison.Baseline?.Report?.RunId != baseline.RunId || comparison.Current?.Report?.RunId != current.RunId)
            throw new KeyNotFoundException("The artifact is not a supported financial movement.");
        Authorize(baseline, access);
        Authorize(current, access);
        // Reproduce the comparison from the retained manifests; a hash alone does not prove the
        // content type or the relationship between a support line and the selected measure.
        var request = new FinancialMovementRequestDto(baseline.RunId, current.RunId, measure.Statement, measure.RowKey, measure.Measure);
        var prior = new StatementMovementProjector(baseline).Project(request, Descriptor(baseline, comparison.Baseline.Report), ct);
        var next = new StatementMovementProjector(current).Project(request, Descriptor(current, comparison.Current.Report), ct);
        var replay = FinancialMovementComparisonEngine.Compare(prior, next, comparison.RetainedAtUtc);
        var json = RetentionJson.FinancialMovementComparisonDto;
        if (!JsonSerializer.SerializeToUtf8Bytes(replay, json).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(comparison, json)))
            throw new InvalidDataException("The retained movement no longer reproduces from its certified ledger inputs.");
        return retained with { Comparison = comparison with { ComparisonId = id } };

        static ReportingIncomeComparisonRunDto Descriptor(ReportingOutputManifest manifest, ReportingIncomeComparisonRunDto saved)
            => ReportingIncomeComparisonEngine.Describe(manifest) with
            {
                Revision = saved.Revision,
                RestatementOfRunId = saved.RestatementOfRunId,
                PublicationLabel = saved.PublicationLabel,
                Status = saved.Status
            };
    }
}
