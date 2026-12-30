using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// Manual settlement decisions consume whole unresolved results from one verified match artifact.
/// The automatic match evidence is immutable. A manual group is a subsequent casework decision.
/// </summary>
public static class StatementManualMatching
{
    public static StatementManualMatchWorkspaceDto Project(
        StatementRunWorkflowResult run, IReadOnlyList<ReconciliationBreakQueueItem> scopedQueue, bool canMatch)
    {
        var import = run.Import;
        var cases = scopedQueue.Where(item => BelongsToRun(item, run)).ToArray();
        var groups = cases.Select(item => item.ManualMatchGroup).OfType<StatementManualMatchGroupDto>()
            .DistinctBy(group => group.MatchGroupId).OrderByDescending(group => group.MatchedAtUtc).ToArray();
        if ((import.ExpectedBankStatementReceiptId is not null || run.BankReview is not null) && run.BankActivityCurrent != true)
            return new(import.ImportId, import.FundAccountId, import.ExternalAccountId, [], groups, false);
        var open = run.Breaks.Where(item => item.Status == "Open").Select(item => item.BreakId).ToHashSet();
        var candidates = new List<StatementMatchCandidateDto>();
        foreach (var item in cases)
        {
            if (item.ManualMatchGroup is not null || item.Version <= 0
                || item.LifecycleState is not (ReconciliationCaseLifecycleState.Open or ReconciliationCaseLifecycleState.Investigating
                    or ReconciliationCaseLifecycleState.AwaitingEvidence or ReconciliationCaseLifecycleState.Reopened)
                || item.Lineage?.ClearedAt is not null
                || item.SourceBreakId is not { } sourceId || !open.Contains(sourceId)
                || run.CaseMatchEvidence?.GetValueOrDefault(sourceId) is not { Tier: "Unmatched" or "Candidate", AmountMeasure: "Net amount" } match
                || match.BankActivity is { Status: not ("Confirmed" or "StatementOnly" or "LedgerOnly") })
                continue;

            // A candidate pair belongs to one break. Never resolve only one of its allocations.
            var members = match.SourceAllocations.Select(row => Candidate(row, true))
                .Concat(match.LedgerAllocations.Select(row => Candidate(row, false))).ToArray();
            if (members.All(row => row is not null))
                candidates.AddRange(members.OfType<StatementMatchCandidateDto>());

            StatementMatchCandidateDto? Candidate(StatementMatchAllocation row, bool statement)
            {
                if (row.Amount is null || row.Quantity is null || string.IsNullOrWhiteSpace(row.Currency)
                    || (match.BankActivity is { } proof && !string.Equals(row.Currency, proof.Currency, StringComparison.OrdinalIgnoreCase))
                    || string.IsNullOrWhiteSpace(row.RecordId) || string.IsNullOrWhiteSpace(row.EvidenceReference)
                    || row.RecordDate is not { } date || date < import.StatementPeriodStart || date > import.StatementPeriodEnd)
                    return null;
                return new(item.BreakId, item.Version, statement, row.EvidenceReference, row.Amount, row.Currency,
                    row.TransactionType ?? "Transaction", date, row.Instrument?.Trim(), row.Quantity, row.RecordId)
                {
                    ComparedAs = row.ComparedAs,
                    SettlementDate = row.SettlementDate,
                    ExternalTransactionId = string.IsNullOrWhiteSpace(row.ExternalTransactionId) ? null : row.ExternalTransactionId.Trim()
                };
            }
        }

        return new(import.ImportId, import.FundAccountId, import.ExternalAccountId, candidates, groups, canMatch);
    }

    public static bool BelongsToRun(ReconciliationBreakQueueItem item, StatementRunWorkflowResult run)
        => run.Import.AccountingScope is { } scope && run.MatchArtifactSha256 is { Length: > 0 } hash
            && item.SourceType == "statement" && item.SourceImportId == run.Import.ImportId
            && item.StatementEvidence?.RunId == run.Import.ImportId && item.StatementEvidence.MatchArtifactSha256 == hash
            && string.Equals(item.FundAccountId, run.Import.FundAccountId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(item.FundProfileId, scope.FundProfileId, StringComparison.OrdinalIgnoreCase)
            && item.LedgerBookId == scope.LedgerBookId && item.AsOfDate == scope.AsOfDate
            && Guid.TryParse(item.AccountingPeriodId, out var periodId) && periodId == scope.AccountingPeriodId;

    public static StatementManualMatchGroupDto Prepare(
        StatementManualMatchWorkspaceDto workspace, StatementManualMatchRequestDto request, string actor, DateTimeOffset now)
    {
        if (!workspace.CanMatch || string.IsNullOrWhiteSpace(actor))
            throw new InvalidOperationException("A permitted operator is required to record a match.");
        if (request.Selection is not { Count: > 0 and <= 100 }
            || request.Selection.Any(item => item is null || string.IsNullOrWhiteSpace(item.BreakId) || item.Version <= 0)
            || request.Selection.DistinctBy(item => item.BreakId, StringComparer.OrdinalIgnoreCase).Count() != request.Selection.Count)
            throw new ArgumentException("Select up to 100 distinct versioned cases.");
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 2000)
            throw new ArgumentException("Enter a match rationale of up to 2,000 characters.");

        var selection = request.Selection.OrderBy(item => item.BreakId, StringComparer.Ordinal).ToArray();
        var reason = request.Reason.Trim();
        var id = "manual-match:" + Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new { workspace.RunId, actor, reason, selection }));
        // Resume any incomplete source/Operations handoffs using the exact durable command.
        if (workspace.Groups.FirstOrDefault(group => group.MatchGroupId == id) is { } retained)
            return retained;

        var selected = selection.ToDictionary(item => item.BreakId, item => item.Version);
        var members = workspace.Candidates.Where(item => selected.TryGetValue(item.BreakId, out var version) && item.Version == version)
            .OrderBy(item => item.BreakId, StringComparer.Ordinal).ThenBy(item => item.RecordId, StringComparer.Ordinal).ToArray();
        if (members.DistinctBy(item => item.BreakId).Count() != selected.Count)
            throw new InvalidOperationException("One or more cases changed or are unavailable. Refresh and review the selection.");
        if (!members.Any(item => item.IsStatement) || !members.Any(item => !item.IsStatement)
            || members.DistinctBy(item => (item.IsStatement, item.RecordId.ToUpperInvariant())).Count() != members.Length)
            throw new ArgumentException("Select distinct records from both the statement and ledger.");
        if (members.Select(item => item.Currency).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1
            || members.Select(item => item.ComparedAs ?? item.Symbol ?? "").Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1
            || members.Select(item => item.Activity).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1)
            throw new ArgumentException("Match only one currency, instrument and transaction type at a time.");
        if (Residual(members, item => item.Amount) != "0" || Residual(members, item => item.Quantity) != "0")
            throw new ArgumentException("The settlement amount and quantity must both balance exactly.");
        return new(id, actor, reason, now, members);
    }

    public static ReconciliationBulkCaseworkRequest BuildCommand(StatementManualMatchGroupDto match)
    {
        var versions = match.Members.DistinctBy(row => row.BreakId).ToDictionary(row => row.BreakId, row => row.Version);
        var id = match.MatchGroupId;
        return new ReconciliationBulkCaseworkRequest(versions.Keys.ToArray(), ReconciliationCaseworkAction.Resolve,
            match.Actor, id, id, "workstation-manual-match", id, DryRun: false, AllowPartialSuccess: false,
            Reason: match.Reason, RootCauseCode: "SettlementAllocation", ResolutionCode: "EvidenceAccepted",
            EvidenceLinks: ["evidence:" + id])
        {
            ManualMatchGroup = match,
            ExpectedVersions = versions,
            PreviewBulkActionId = id + ":preview",
            RequireReviewedPreview = true
        };
    }

    // decimal.Add may discard low-order digits at large magnitudes. Sum in exact 10^-28 units.
    public static string? Residual(StatementMatchCandidateDto[] members, Func<StatementMatchCandidateDto, string> field)
    {
        var residual = BigInteger.Zero;
        foreach (var item in members)
        {
            var text = field(item);
            if (!decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var number) || number.ToString(CultureInfo.InvariantCulture) != text)
                return null;
            var bits = decimal.GetBits(number);
            var magnitude = ((BigInteger)(uint)bits[2] << 64) + ((BigInteger)(uint)bits[1] << 32) + (uint)bits[0];
            var units = magnitude * BigInteger.Pow(10, 28 - number.Scale);
            residual += item.IsStatement == (number >= 0m) ? units : -units;
        }
        if (residual.IsZero)
            return "0";
        var digits = BigInteger.Abs(residual).ToString(CultureInfo.InvariantCulture).PadLeft(29, '0');
        return (residual.Sign < 0 ? "-" : "") + digits.Insert(digits.Length - 28, ".").TrimEnd('0').TrimEnd('.');
    }
}
