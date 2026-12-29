using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Integrity;

namespace Meridian.Application.DirectLending;

/// <summary>
/// Previews and imports servicer statement batches and applies selected rows to loan servicing.
/// </summary>
public sealed partial class DirectLendingServicerStatementService : IDirectLendingServicerStatementService
{
    private const string ApplyOutcomeUnknownCode = "servicer-statement.apply-outcome-unknown";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IDirectLendingService _directLendingService;

    private readonly IServicerStatementBatchStore _store;

    private readonly IServicerSourcePolicy? _sourcePolicy;
    private readonly SemaphoreSlim _mutationGate;

    public DirectLendingServicerStatementService(IDirectLendingService directLendingService,
        IServicerStatementBatchStore? store = null, IServicerSourcePolicy? sourcePolicy = null)
    {
        _directLendingService = directLendingService;
        _store = store ?? new InMemoryServicerStatementBatchStore();
        if (directLendingService is PostgresDirectLendingService && !_store.IsPostgres)
            throw new InvalidOperationException("PostgreSQL servicing requires its own transactional statement authority.");
        _sourcePolicy = sourcePolicy;
        _mutationGate = _store.MutationGate ?? new SemaphoreSlim(1, 1);
    }

    public async Task<ServicerStatementPreviewDto> PreviewAsync(ServicerStatementImportRequestDto request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var state = await _store.LoadAsync(ct).ConfigureAwait(false);
        return (await PlanAsync(request, state, ct).ConfigureAwait(false)).Preview;
    }

    private sealed record Intake(ServicerStatementPreviewDto Preview, ServicerSourceBinding? Source,
        IReadOnlyDictionary<string, RetainedFacilityEvidence> Facilities, IReadOnlyList<ServicerStatementRowDto> Input,
        bool Valid);

    private async Task<Intake> PlanAsync(ServicerStatementImportRequestDto request, ServicerStatementState state, CancellationToken ct)
    {
        var source = _sourcePolicy?.Resolve(request.SourceBindingId, request.SourceAccountId);
        var scope = source is null ? null : ServicerRemittanceScope.From(source);
        var denied = source == null
            ? _sourcePolicy?.IsConfigured == true || request.SourceBindingId != null || request.SourceAccountId != null
            : _store.IsPostgres && request.Kind == ServicerStatementKind.Remittance && source.LedgerBookId == null;
        var facilities = new Dictionary<string, RetainedFacilityEvidence>(StringComparer.Ordinal);
        var rows = await NormalizeRowsAsync(request, ct).ConfigureAwait(false);
        var mappedRows = new List<ServicerStatementRowDto>(rows.Count);
        var issues = new List<ServicerStatementValidationIssueDto>();
        var queries = (_directLendingService as PostgresDirectLendingService)?.StatementQueries;
        IEnumerable<Guid> candidates = denied ? [] : source != null ? source.LoanIds.Distinct()
            : queries != null ? await queries.StatementLoanIdsAsync(ct).ConfigureAwait(false)
            : (await _directLendingService.GetPortfolioSummaryAsync(ct).ConfigureAwait(false)).Loans.Select(l => l.LoanId);
        var contractByLoan = new Dictionary<Guid, LoanContractDetailDto>();
        // Each reference keeps every loan that carries it. One borrower commonly has several
        // facilities, so a reference is only an identification when it names exactly one loan.
        var loansBySecurityId = new Dictionary<string, HashSet<Guid>>(StringComparer.Ordinal);
        var loansBySymbol = new Dictionary<string, HashSet<Guid>>(StringComparer.OrdinalIgnoreCase);
        var loansByBorrower = new Dictionary<string, HashSet<Guid>>(StringComparer.OrdinalIgnoreCase);
        var loansByFacility = new Dictionary<string, HashSet<Guid>>(StringComparer.OrdinalIgnoreCase);

        foreach (var candidateId in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var contract = queries == null
                ? await _directLendingService.GetLoanAsync(candidateId, ct).ConfigureAwait(false)
                : (await queries.ReadStatementLoanAsync(candidateId, ct).ConfigureAwait(false))?.Contract;
            if (contract is null)
            {
                continue;
            }

            contractByLoan[candidateId] = contract;
            if (contract.CurrentTerms.SecurityMasterReference is { } security && security.SecurityId != Guid.Empty)
            {
                IndexLoanReference(loansBySecurityId, security.SecurityId.ToString("D"), candidateId);
            }
            IndexLoanReference(loansByBorrower, contract.Borrower.BorrowerName, candidateId);
            IndexLoanReference(loansByFacility, contract.FacilityName, candidateId);
            IndexLoanReference(loansBySymbol, contract.CurrentTerms.SecurityMasterReference?.Symbol, candidateId);
        }

        // Numbers this servicer has already used for a loan. A number is one more reference: it
        // must agree with the row's other references like any of them.
        var loansByServicerNumber = new Dictionary<string, HashSet<Guid>>(StringComparer.OrdinalIgnoreCase);
        foreach (var known in state.LoanNumbers)
        {
            if (known.Scope == scope && (scope != null ||
                string.Equals(known.ServicerName.Trim(), request.ServicerName?.Trim(), StringComparison.OrdinalIgnoreCase))
                && contractByLoan.ContainsKey(known.LoanId))
            {
                IndexLoanReference(loansByServicerNumber, known.ServicerLoanNumber, known.LoanId);
            }
        }

        foreach (var row in rows)
        {
            var rowIssues = new List<ServicerStatementValidationIssueDto>(row.Issues ?? []);
            if (denied || source is not null && (row.LoanId is Guid explicitLoan && !source.LoanIds.Contains(explicitLoan)
                || (row.FundAccountId ?? request.FundAccountId ?? (row.Kind == ServicerStatementKind.Position ? source.FundAccountId : null)) != source.FundAccountId
                || (row.CashAccountId ?? request.CashAccountId ?? (row.Kind == ServicerStatementKind.Position ? source.CashAccountId : null)) != source.CashAccountId))
                rowIssues.Add(Issue("servicer-statement.scope-forbidden", "Error", "The source or target is outside the authorized scope.", row.RowId));

            var resolution = ResolveLoan(row, contractByLoan, loansBySecurityId, loansBySymbol, loansByBorrower, loansByFacility, loansByServicerNumber);
            var loanId = rowIssues.Any(IsHardIssue) ? null : resolution.LoanId;
            var contract = loanId is Guid id && contractByLoan.TryGetValue(id, out var resolvedContract) ? resolvedContract : null;
            var status = row.Status;

            if (rowIssues.Any(IsHardIssue))
            {
                status = ServicerStatementRowStatus.Rejected;
            }
            else if (loanId is null)
            {
                status = ServicerStatementRowStatus.Unmapped;
                rowIssues.Add(resolution.Outcome switch
                {
                    LoanResolutionOutcome.UnknownSecurityId => Issue(
                        "servicer-statement.security-id-unknown", "Error",
                        "No Direct Lending contract carries the supplied security id.", row.RowId, "securityId"),
                    LoanResolutionOutcome.UnknownLoanId => Issue(
                        "servicer-statement.loan-id-unknown",
                        "Error",
                        "Row names a loan id that is not a Direct Lending loan. Its other references were not used in its place.",
                        row.RowId,
                        "loanId"),
                    LoanResolutionOutcome.Conflicting => Issue(
                        "servicer-statement.loan-reference-conflict",
                        "Error",
                        $"Row references disagree about the loan ({resolution.Detail}). Correct the row so every reference names the same loan.",
                        row.RowId,
                        "loanId"),
                    LoanResolutionOutcome.Ambiguous => Issue(
                        "servicer-statement.loan-ambiguous",
                        "Error",
                        $"Row references match {resolution.CandidateCount} loans ({resolution.Detail}). Add the loan id, security symbol or facility name that singles one out.",
                        row.RowId,
                        "loanId"),
                    _ => Issue("servicer-statement.loan-unmapped", "Error", "Row does not resolve to a Direct Lending loan.", row.RowId, "loanId")
                });
            }

            else if (!string.IsNullOrWhiteSpace(row.SecuritySymbol) && !loansBySymbol.ContainsKey(row.SecuritySymbol.Trim()))
            {
                // The row resolved on its other references, but it names a security no loan
                // carries. That is worth a reviewer's eye before the row is applied.
                rowIssues.Add(Issue(
                    "servicer-statement.security-symbol-unrecognised",
                    "Warning",
                    "Row names a security symbol no Direct Lending loan carries; it was matched on its other references.",
                    row.RowId,
                    "securitySymbol"));
            }

            if (row.StatementDate is DateOnly rowStatementDate && rowStatementDate != request.StatementDate)
            {
                rowIssues.Add(Issue("servicer-statement.statement-date-mismatch", "Warning", "Row statement date differs from the batch statement date.", row.RowId, "statementDate"));
            }

            if (row.Currency is { } currency && contract is not null && currency != contract.CurrentTerms.BaseCurrency)
            {
                status = ServicerStatementRowStatus.Rejected;
                rowIssues.Add(Issue("servicer-statement.currency-mismatch", "Error", "Row currency does not match the loan base currency.", row.RowId, "currency"));
            }

            if (request.Kind is ServicerStatementKind.Remittance or ServicerStatementKind.Mixed && row.Kind is ServicerStatementKind.Remittance or ServicerStatementKind.Mixed)
            {
                if ((row.GrossAmount ?? 0m) <= 0m)
                {
                    status = ServicerStatementRowStatus.Rejected;
                    rowIssues.Add(Issue("servicer-statement.amount-missing", "Error", "Remittance rows require a positive gross amount.", row.RowId, "grossAmount"));
                }
                else if (!AmountsMatchOperation(row))
                {
                    status = ServicerStatementRowStatus.Rejected;
                    rowIssues.Add(Issue("servicer-statement.amount-mismatch", "Error",
                        "The payment components must match the gross receipt and its operation.", row.RowId, "grossAmount"));
                }
                else if (status == ServicerStatementRowStatus.Mapped && rowIssues.All(static issue => !IsHardIssue(issue)))
                {
                    status = ServicerStatementRowStatus.ReadyToApply;
                }
            }

            if (string.IsNullOrWhiteSpace(row.FundAccountId ?? request.FundAccountId))
            {
                rowIssues.Add(Issue("servicer-statement.fund-account-unmapped", "Warning", "Row has no mapped fund account.", row.RowId, "fundAccountId"));
            }

            if ((row.Kind is ServicerStatementKind.Remittance or ServicerStatementKind.Mixed) &&
                string.IsNullOrWhiteSpace(row.CashAccountId ?? request.CashAccountId))
            {
                rowIssues.Add(Issue("servicer-statement.cash-account-unmapped", "Warning", "Remittance row has no mapped cash account.", row.RowId, "cashAccountId"));
            }

            if (row.Kind == ServicerStatementKind.Position && state.Batches.Any(b =>
                b.Scope == scope && b.Batch.Rows.Any(r => r.RowHash == row.RowHash)))
            {
                status = ServicerStatementRowStatus.Duplicate;
                rowIssues.Add(Issue("servicer-statement.duplicate-row", "Error", "Position row was already imported.", row.RowId, "rowHash"));
            }

            if (contract != null && row.Kind == ServicerStatementKind.Remittance)
            {
                if (row.Currency == null)
                    rowIssues.AddRange(RemittanceIdentity.ValidateAmounts(row, contract.CurrentTerms.BaseCurrency));
                var terms = contract.TermsVersions.SingleOrDefault(t => t.VersionNumber == contract.CurrentTermsVersion);
                if (terms == null || string.IsNullOrWhiteSpace(terms.TermsHash))
                    rowIssues.Add(Issue("servicer-statement.terms-missing", "Error", "The loan has no matching terms revision.", row.RowId));
                else
                    facilities[row.RowId] = new(row.LoanId, row.SecurityId, row.SecuritySymbol,
                        terms.VersionNumber, terms.TermsHash, MappingGeneration(state, scope, row.ServicerLoanNumber));
                if (status == ServicerStatementRowStatus.ReadyToApply && rowIssues.Any(IsHardIssue))
                    status = ServicerStatementRowStatus.Rejected;
            }

            var securityId = contract?.CurrentTerms.SecurityMasterReference?.SecurityId ?? row.SecurityId;
            var symbol = contract?.CurrentTerms.SecurityMasterReference?.Symbol ?? row.SecuritySymbol;
            var normalized = row with
            {
                Status = status,
                LoanId = loanId,
                SecurityId = securityId,
                SecuritySymbol = symbol,
                FundAccountId = row.FundAccountId ?? request.FundAccountId,
                CashAccountId = row.CashAccountId ?? request.CashAccountId,
                StatementDate = row.StatementDate ?? request.StatementDate,
                Issues = rowIssues,
                EvidenceRoute = row.EvidenceRoute
            };
            mappedRows.Add(normalized);
            issues.AddRange(rowIssues);
        }

        RefuseInconsistentServicerNumbers(mappedRows, issues, loansByServicerNumber);
        RefuseRepeatedRowIds(mappedRows, issues);

        var valid = mappedRows.Count > 0 && !issues.Any(IsHardIssue);
        if (valid && request.Kind == ServicerStatementKind.Remittance)
            Classify(state, source, mappedRows, issues, facilities);

        var preview = BuildPreview(null, request,
            ComputeHash(request.RawPayload ?? JsonSerializer.Serialize(request.Rows ?? [], JsonOptions)), mappedRows, issues)
            with
        { SourceBindingId = source?.SourceBindingId, SourceAccountId = source?.SourceAccountId };
        return new(preview, source, facilities, rows, valid);
    }

    /// <summary>
    /// A row is applied, and its outcome retained, by its row id. Two rows sharing an id could not
    /// be told apart: applying one would mark both applied. Every row carrying a repeated id is
    /// refused.
    /// </summary>
    private static void RefuseRepeatedRowIds(List<ServicerStatementRowDto> rows, List<ServicerStatementValidationIssueDto> issues)
    {
        var repeated = rows
            .GroupBy(static row => row.RowId, StringComparer.Ordinal)
            .Where(static group => group.Count() > 1)
            .Select(static group => group.Key)
            .ToHashSet(StringComparer.Ordinal);
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (!repeated.Contains(row.RowId))
            {
                continue;
            }

            var issue = Issue(
                "servicer-statement.row-id-repeated",
                "Error",
                $"Row id '{row.RowId}' appears on more than one row. Each row needs its own id.",
                row.RowId,
                "rowId");
            rows[index] = row with { Status = ServicerStatementRowStatus.Rejected, Issues = [.. row.Issues ?? [], issue] };
            issues.Add(issue);
        }
    }

    /// <summary>
    /// A servicer loan number seen for the first time must name one loan within the file. Rows that
    /// carry the same new number but identify different loans are refused, so the file cannot
    /// establish the number for either.
    /// </summary>
    private static void RefuseInconsistentServicerNumbers(
        List<ServicerStatementRowDto> rows,
        List<ServicerStatementValidationIssueDto> issues,
        IReadOnlyDictionary<string, HashSet<Guid>> knownNumbers)
    {
        var inconsistent = rows
            .Where(row => row.LoanId.HasValue && !string.IsNullOrWhiteSpace(row.ServicerLoanNumber) && !knownNumbers.ContainsKey(row.ServicerLoanNumber.Trim()))
            .GroupBy(static row => row.ServicerLoanNumber!.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(static group => group.Select(static row => row.LoanId).Distinct().Count() > 1)
            .SelectMany(static group => group.Select(static row => row.RowId))
            .ToHashSet(StringComparer.Ordinal);
        if (inconsistent.Count == 0)
        {
            return;
        }

        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (!inconsistent.Contains(row.RowId))
            {
                continue;
            }

            var issue = Issue(
                "servicer-statement.servicer-loan-number-inconsistent",
                "Error",
                $"Servicer loan number '{row.ServicerLoanNumber!.Trim()}' appears on rows that identify different loans.",
                row.RowId,
                "servicerLoanNumber");
            rows[index] = row with { Status = ServicerStatementRowStatus.Rejected, Issues = [.. row.Issues ?? [], issue] };
            issues.Add(issue);
        }
    }

    private static ServicerStatementPreviewDto BuildPreview(Guid? batchId, ServicerStatementImportRequestDto request, string rawPayloadHash, IReadOnlyList<ServicerStatementRowDto> rows, IReadOnlyList<ServicerStatementValidationIssueDto> issues)
    {
        var mapped = rows.Count(static row => row.Status is ServicerStatementRowStatus.Mapped or ServicerStatementRowStatus.ReadyToApply or ServicerStatementRowStatus.Applied);
        var hardIssueCount = issues.Count(IsHardIssue);
        var status = hardIssueCount > 0
            ? "ReviewRequired"
            : rows.Count == 0
                ? "Empty"
                : "Ready";
        var suggestions = new List<string>();
        if (rows.Any(static row => row.Status == ServicerStatementRowStatus.Unmapped))
        {
            suggestions.Add("Map unmapped rows to Direct Lending loans or Security Master symbols before import.");
        }
        if (rows.Any(static row => row.Status == ServicerStatementRowStatus.ReadyToApply))
        {
            suggestions.Add("Review ready remittance rows and apply selected accepted rows.");
        }
        if (issues.Any(static issue => issue.IssueCode.Contains("fund-account", StringComparison.OrdinalIgnoreCase)))
        {
            suggestions.Add("Attach fund account evidence before close review.");
        }

        return new ServicerStatementPreviewDto(
            batchId,
            request.Kind,
            request.ServicerName,
            request.StatementDate,
            request.SourceFormat,
            request.SourceFileName,
            rawPayloadHash,
            rows.Count,
            mapped,
            rows.Count(static row => row.Status == ServicerStatementRowStatus.Unmapped),
            rows.Count(static row => row.Status == ServicerStatementRowStatus.Duplicate),
            rows.Count(static row => row.Status == ServicerStatementRowStatus.ReadyToApply),
            rows.Count(static row => row.Status == ServicerStatementRowStatus.Applied),
            status,
            rows,
            issues,
            suggestions,
            batchId is Guid id ? $"/api/loans/servicer-statements/{id:D}" : null,
            request.StatementRunId);
    }

    private static CreateServicerReportBatchRequest ToServicerReportBatchRequest(ServicerStatementImportRequestDto request, ServicerStatementPreviewDto preview)
    {
        var positionLines = preview.Rows
            .Where(static row => row.Kind is ServicerStatementKind.Position or ServicerStatementKind.Mixed)
            .Select(row => new ServicerPositionReportLineImportDto(
                row.LoanId!.Value,
                row.PrincipalOutstanding,
                row.InterestAccruedUnpaid,
                row.FeesAccruedUnpaid,
                row.PenaltyAccruedUnpaid,
                row.CommitmentAvailable,
                null,
                null,
                null,
                row.RawPayloadJson))
            .ToArray();
        var transactionLines = preview.Rows
            .Where(static row => row.Kind is ServicerStatementKind.Remittance or ServicerStatementKind.Mixed)
            .Select(row => new ServicerTransactionReportLineImportDto(
                row.LoanId!.Value,
                row.SuggestedApplyMode?.ToString() ?? "ServicerRemittance",
                row.EffectiveDate ?? row.StatementDate ?? request.StatementDate,
                row.EffectiveDate,
                row.SettlementDate,
                row.GrossAmount ?? 0m,
                row.PrincipalAmount,
                row.InterestAmount,
                row.FeeAmount,
                row.PenaltyAmount,
                row.Currency,
                row.ExternalRef,
                row.RawPayloadJson,
                row.SourceEventId))
            .ToArray();

        return new CreateServicerReportBatchRequest(
            request.ServicerName,
            request.Kind.ToString(),
            request.SourceFormat,
            request.StatementDate,
            request.SourceFileName,
            preview.RawPayloadHash,
            request.Notes,
            positionLines,
            transactionLines);
    }

    private enum LoanResolutionOutcome
    {
        Resolved,
        Unmapped,
        UnknownLoanId,
        UnknownSecurityId,
        Conflicting,
        Ambiguous
    }

    private readonly record struct LoanResolution(LoanResolutionOutcome Outcome, Guid? LoanId, int CandidateCount, string? Detail);

    private static void IndexLoanReference(Dictionary<string, HashSet<Guid>> index, string? reference, Guid loanId)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return;
        }

        var key = reference.Trim();
        if (!index.TryGetValue(key, out var loans))
        {
            index[key] = loans = [];
        }

        loans.Add(loanId);
    }

    /// <summary>
    /// Identifies the loan a servicer row belongs to from every reference the row supplies.
    /// <para>
    /// A row resolves only when the references that match any loan agree on exactly one. A row
    /// whose references name different loans, or whose only matching reference is shared by
    /// several loans (a borrower with two facilities), is left unresolved so that no payment,
    /// fee or penalty can be applied to a loan the servicer did not single out. A reference that
    /// matches no loan says nothing either way, except an explicit loan or security id, which is never
    /// replaced by a weaker reference.
    /// </para>
    /// </summary>
    private static LoanResolution ResolveLoan(
        ServicerStatementRowDto row,
        IReadOnlyDictionary<Guid, LoanContractDetailDto> contractByLoan,
        IReadOnlyDictionary<string, HashSet<Guid>> loansBySecurityId,
        IReadOnlyDictionary<string, HashSet<Guid>> loansBySymbol,
        IReadOnlyDictionary<string, HashSet<Guid>> loansByBorrower,
        IReadOnlyDictionary<string, HashSet<Guid>> loansByFacility,
        IReadOnlyDictionary<string, HashSet<Guid>> loansByServicerNumber)
    {
        HashSet<Guid>? candidates = null;
        var matched = new List<string>(4);

        if (row.LoanId is Guid rowLoanId)
        {
            if (!contractByLoan.ContainsKey(rowLoanId))
            {
                return new LoanResolution(LoanResolutionOutcome.UnknownLoanId, null, 0, null);
            }

            candidates = [rowLoanId];
            matched.Add("loan id");
        }

        var securityId = row.SecurityId?.ToString("D");
        if (securityId is not null && !loansBySecurityId.ContainsKey(securityId))
        {
            return new LoanResolution(LoanResolutionOutcome.UnknownSecurityId, null, 0, null);
        }

        if (!Narrow(loansBySecurityId, securityId, "security id") ||
            !Narrow(loansBySymbol, row.SecuritySymbol, "security symbol") ||
            !Narrow(loansByBorrower, row.BorrowerReference, "borrower") ||
            !Narrow(loansByFacility, row.ExternalLoanReference, "facility") ||
            !Narrow(loansByServicerNumber, row.ServicerLoanNumber, "servicer loan number"))
        {
            return new LoanResolution(LoanResolutionOutcome.Conflicting, null, 0, string.Join(", ", matched));
        }

        if (candidates is null)
        {
            return new LoanResolution(LoanResolutionOutcome.Unmapped, null, 0, null);
        }

        return candidates.Count == 1
            ? new LoanResolution(LoanResolutionOutcome.Resolved, candidates.Single(), 1, null)
            : new LoanResolution(LoanResolutionOutcome.Ambiguous, null, candidates.Count, string.Join(", ", matched));

        bool Narrow(IReadOnlyDictionary<string, HashSet<Guid>> index, string? reference, string label)
        {
            if (string.IsNullOrWhiteSpace(reference) || !index.TryGetValue(reference.Trim(), out var loans))
            {
                return true;
            }

            matched.Add(label);
            if (candidates is null)
            {
                candidates = [.. loans];
                return true;
            }

            candidates.IntersectWith(loans);
            return candidates.Count > 0;
        }
    }

    private static ServicerStatementApplyMode InferApplyMode(ServicerStatementRowDto row)
        => (row.InterestAmount ?? 0m) > 0m || (row.FeeAmount ?? 0m) > 0m || (row.PenaltyAmount ?? 0m) > 0m
            ? ServicerStatementApplyMode.ApplyMixedPayment
            : ServicerStatementApplyMode.ApplyPrincipalPayment;

    private static ServicerStatementValidationIssueDto Issue(string code, string severity, string message, string? rowId = null, string? field = null)
        => new(code, severity, message, rowId, field);

    private static bool IsHardIssue(ServicerStatementValidationIssueDto issue)
        => issue.Severity.Equals("Error", StringComparison.OrdinalIgnoreCase) ||
           issue.Severity.Equals("Critical", StringComparison.OrdinalIgnoreCase);

    private static string ComputeHash(string value)
        => Sha256Digest.ComputeUtf8(value);
}
