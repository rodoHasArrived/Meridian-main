using Meridian.Contracts.DirectLending;

namespace Meridian.Application.DirectLending;

public sealed partial class DirectLendingServicerStatementService
{
    private static long MappingGeneration(ServicerStatementState state, ServicerRemittanceScope? scope, string? number) =>
        string.IsNullOrWhiteSpace(number) ? 0 : 1L + state.Revocations.Count(n => n.Scope == scope
            && string.Equals(n.ServicerLoanNumber, number.Trim(), StringComparison.OrdinalIgnoreCase));

    private static ServicerStatementApplyMode Mode(ServicerStatementRowDto row) =>
        row.SuggestedApplyMode ?? InferApplyMode(row);

    internal static bool AmountsMatchOperation(ServicerStatementRowDto row)
    {
        if (row.GrossAmount is not decimal gross || gross <= 0m)
            return false;

        var principal = row.PrincipalAmount ?? 0m;
        var interest = row.InterestAmount ?? 0m;
        var fee = row.FeeAmount ?? 0m;
        var penalty = row.PenaltyAmount ?? 0m;
        // Subtract only after checking each component, including for untrusted legacy rows.
        if (principal < 0m || principal > gross || interest < 0m || interest > gross - principal ||
            fee < 0m || fee > gross - principal - interest || penalty < 0m || penalty > gross - principal - interest - fee)
            return false;

        return Mode(row) switch
        {
            ServicerStatementApplyMode.ApplyPrincipalPayment =>
                (row.PrincipalAmount ?? gross) == gross && interest == 0m && fee == 0m && penalty == 0m,
            ServicerStatementApplyMode.AssessFee =>
                (row.FeeAmount ?? gross) == gross && principal == 0m && interest == 0m && penalty == 0m,
            ServicerStatementApplyMode.ApplyMixedPayment => gross - principal - interest - fee == penalty,
            _ => true
        };
    }

    private static bool SameOperation(ServicerStatementRowDto left, ServicerStatementRowDto right) =>
        Mode(left) == Mode(right) && left.ExternalRef == right.ExternalRef &&
        (left.EffectiveDate ?? left.StatementDate) == (right.EffectiveDate ?? right.StatementDate);

    private static string[] Differences(ServicerStatementRowDto a, ServicerStatementRowDto b)
    {
        var result = new List<string>();
        if (a.LoanId != b.LoanId)
            result.Add("loanId");
        if (a.FundAccountId != b.FundAccountId)
            result.Add("fundAccountId");
        if (a.CashAccountId != b.CashAccountId)
            result.Add("cashAccountId");
        if (a.Currency != b.Currency)
            result.Add("currency");
        if (a.EffectiveDate != b.EffectiveDate)
            result.Add("effectiveDate");
        if (a.SettlementDate != b.SettlementDate)
            result.Add("settlementDate");
        if (a.GrossAmount != b.GrossAmount)
            result.Add("grossAmount");
        if (a.PrincipalAmount != b.PrincipalAmount)
            result.Add("principalAmount");
        if (a.InterestAmount != b.InterestAmount)
            result.Add("interestAmount");
        if (a.FeeAmount != b.FeeAmount)
            result.Add("feeAmount");
        if (a.PenaltyAmount != b.PenaltyAmount)
            result.Add("penaltyAmount");
        if (Mode(a) != Mode(b))
            result.Add("applyMode");
        if (a.ExternalRef != b.ExternalRef)
            result.Add("externalRef");
        if ((a.EffectiveDate ?? a.StatementDate) != (b.EffectiveDate ?? b.StatementDate))
            result.Add("applicationDate");
        return result.ToArray();
    }

    // A reservation prevents a second owner. It does not make the proposed ID a verified
    // predecessor. Only an accepted revision or an explicit LinkExisting decision can do that.
    private sealed class ReceiptHistory
    {
        private readonly ServicerSourceBinding? _binding;
        private readonly ServicerRemittanceScope? _scope;
        private readonly long _version;
        private readonly Dictionary<string, RemittanceAlias> _aliases;
        private readonly Dictionary<Guid, ServicerStatementRowDto[]> _history;
        private readonly HashSet<(Guid? Owner, string? Key)> _accepted = [];
        private readonly HashSet<(Guid? Owner, string? Key, string? Predecessor)> _links = [];
        private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
        private readonly HashSet<string> _manualClaims = new(StringComparer.Ordinal);
        private readonly HashSet<(DateOnly? Date, decimal? Gross)> _unidentifiedReceipts = [];
        private readonly Dictionary<(Guid Owner, long Revision), RetainedFacilityEvidence> _facilities = [];
        private readonly HashSet<Guid> _open;
        private readonly HashSet<Guid> _committed;
        internal bool LegacyCoverage { get; }

        internal ReceiptHistory(ServicerStatementState state, ServicerSourceBinding? binding)
        {
            _binding = binding;
            _scope = binding is null ? null : ServicerRemittanceScope.From(binding);
            _version = state.Version;
            _aliases = state.Aliases.ToDictionary(a => a.Key, StringComparer.Ordinal);
            var batches = state.Batches.Where(b => b.Scope == _scope).ToArray();
            _history = batches.SelectMany(b => b.Batch.Rows).Where(r => r.Identity?.OwnerId != null)
                .GroupBy(r => r.Identity!.OwnerId!.Value)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.Identity!.Revision).ToArray());
            foreach (var batch in batches)
            {
                foreach (var row in batch.Batch.Rows)
                {
                    if (row.Identity?.OwnerId is Guid owner && batch.Facilities.TryGetValue(row.RowId, out var evidence))
                        _facilities[(owner, row.Identity.Revision)] = evidence;
                }
            }
            _open = batches.SelectMany(b => b.ApplyAttempts)
                .Where(a => a.Applied == null && a.Claim != null).Select(a => a.Claim!.OwnerId).ToHashSet();
            _committed = state.Receipts.Select(r => r.OwnerId).ToHashSet();

            // Unscoped history cannot safely be attributed using today's mapping. Never expose a
            // legacy candidate, route or facility to a caller solely on a hash or economic match.
            LegacyCoverage = state.Batches.Any(b => (b.Scope == null || b.Scope == _scope) &&
                b.Batch.Rows.Any(r => r.Kind != ServicerStatementKind.Position && r.Identity == null));

            foreach (var (owner, history) in _history)
            {
                foreach (var row in history)
                {
                    // A manually generated evidence key is not a provider event or predecessor.
                    if (row.SourceEventId != null && _scope?.Key(row.SourceEventId) == row.Identity!.EventKey)
                    {
                        _accepted.Add((owner, row.Identity.EventKey));
                        _links.Add((owner, row.Identity.EventKey, row.CorrectsSourceEventId));
                    }
                    if (row.Status == ServicerStatementRowStatus.Applied)
                        _committed.Add(owner);
                }
            }

            foreach (var entry in state.Reviews.Where(c => c.Scope == _scope))
            {
                var review = entry.Review;
                var row = review.Proposed;
                if (row.Identity?.EventKey is not string key)
                {
                    // Adjudication can prove a receipt without establishing a provider alias.
                    // Keep the original assertion as review evidence, never as authority to
                    // identify or hold the owner. A pending weak assertion proves nothing.
                    if (review.Decision is "ConfirmDistinct" or "LinkExisting")
                    {
                        if (row.SourceEventId is string original)
                            _manualClaims.Add(original);
                        else
                            _unidentifiedReceipts.Add(ReceiptFacts(row));
                    }
                    continue;
                }
                if (review.Decision == "LinkExisting" && review.LinkedOwnerId is Guid linked)
                {
                    _accepted.Add((linked, key));
                    _links.Add((linked, key, row.CorrectsSourceEventId));
                }
                else if (review.Decision == null)
                {
                    _pending.Add(key);
                    _links.Add((row.Identity.OwnerId, key, row.CorrectsSourceEventId));
                }
            }
        }

        private static (DateOnly? Date, decimal? Gross) ReceiptFacts(ServicerStatementRowDto row) =>
            (row.EffectiveDate ?? row.SettlementDate ?? row.StatementDate, row.GrossAmount);

        internal ServicerRemittanceIdentityDto Observe(ServicerStatementRowDto row, RetainedFacilityEvidence? current)
        {
            var target = RemittanceIdentity.AttributionHash(_binding?.TenantId ?? "", _binding?.EntityId ?? "",
                row.LoanId!.Value, row.FundAccountId, row.CashAccountId);
            var facts = RemittanceIdentity.ReportedHash(row);
            var observation = new ServicerRemittanceIdentityDto("IdentityReview", null, target, facts, ExpectedVersion: _version);
            var invalid = observation with { Disposition = "InvalidPredecessor" };

            // An unverified assertion must not look up a real owner, reveal a prior route or
            // create a hold against it. The operator can supply independent evidence at review.
            if (_scope == null || _binding?.StableEventIds != true || row.SourceEventId == null)
                return row.CorrectsSourceEventId == null ? observation : invalid;

            var key = _scope.Key(row.SourceEventId);
            var alias = _aliases.GetValueOrDefault(key);
            var predecessor = row.CorrectsSourceEventId is { } from ? _aliases.GetValueOrDefault(_scope.Key(from)) : null;
            if (alias != null && (alias.Scope != _scope || alias.SourceId != row.SourceEventId) ||
                predecessor != null && (predecessor.Scope != _scope || predecessor.SourceId != row.CorrectsSourceEventId))
                return observation with { Disposition = "Forbidden" };

            // A new edge may start only from an accepted alias. A known key can repeat an
            // existing edge (including its pending proposal) but cannot be reparented, even
            // inside the same owner. This prevents reversing an A <- B correction into a cycle.
            if (row.CorrectsSourceEventId != null &&
                (predecessor == null || key == predecessor.Key || !_accepted.Contains((predecessor.OwnerId, predecessor.Key)) ||
                 alias != null && (alias.OwnerId != predecessor.OwnerId ||
                    !_links.Contains((alias.OwnerId, key, row.CorrectsSourceEventId)))))
                return invalid;

            observation = observation with { EventKey = key };
            if (alias == null && _manualClaims.Contains(row.SourceEventId))
                return observation;
            if ((alias?.OwnerId ?? predecessor?.OwnerId) is not Guid owner)
                return LegacyCoverage || _pending.Contains(key) || _unidentifiedReceipts.Contains(ReceiptFacts(row))
                    ? observation : observation with { Disposition = "New" };

            if (!_history.TryGetValue(owner, out var known) ||
                known.Any(r => r.LoanId is not Guid loan || !_binding.Allows(loan, r.FundAccountId, r.CashAccountId)))
                return observation with { Disposition = "Forbidden", EventKey = null };

            var prior = known[0];
            var acceptedAlias = _accepted.Contains((owner, key));
            bool Matches(ServicerStatementRowDto r) => r.Identity!.AttributionHash == target &&
                r.Identity.ReportedHash == facts && SameOperation(r, row) && Differences(r, row).Length == 0;

            string disposition;
            if (_open.Contains(owner))
                disposition = "OutcomeUnknown";
            else if (!acceptedAlias && row.CorrectsSourceEventId == null)
                return invalid; // A disputed or reserved alias cannot silently become a new receipt.
            else if (acceptedAlias && Matches(prior))
            {
                // Reopen only an unapplied receipt for explicit replacement review. An amendment
                // never creates a new owner or grants permission to post the earlier revision.
                if (!_committed.Contains(owner) && current != null &&
                    _facilities.TryGetValue((owner, prior.Identity!.Revision), out var retained) &&
                    (current.TermsVersion != retained.TermsVersion || current.TermsHash != retained.TermsHash))
                {
                    return observation with
                    {
                        Disposition = "OperationConflict",
                        OwnerId = owner,
                        Revision = prior.Identity.Revision,
                        PriorEvidenceRoute = prior.EvidenceRoute,
                        Differences = ["termsVersion"]
                    };
                }
                disposition = "Repeat";
            }
            else if (acceptedAlias && known.Skip(1).Any(Matches))
                disposition = "SupersededReplay";
            else if (_committed.Contains(owner))
                disposition = "AppliedCorrection";
            else if (target != prior.Identity!.AttributionHash)
                disposition = "AttributionConflict";
            else if (facts != prior.Identity.ReportedHash)
                disposition = "EconomicConflict";
            else
                disposition = "OperationConflict";

            return observation with
            {
                Disposition = disposition,
                OwnerId = owner,
                Revision = prior.Identity!.Revision,
                PriorEvidenceRoute = prior.EvidenceRoute,
                Differences = Differences(prior, row)
            };
        }
    }

    private static void Classify(ServicerStatementState state, ServicerSourceBinding? binding,
        List<ServicerStatementRowDto> rows, List<ServicerStatementValidationIssueDto> issues,
        IReadOnlyDictionary<string, RetainedFacilityEvidence> facilities)
    {
        var history = new ReceiptHistory(state, binding);
        for (var i = 0; i < rows.Count; i++)
            rows[i] = rows[i] with { Identity = history.Observe(rows[i], facilities.GetValueOrDefault(rows[i].RowId)) };

        // Group before mutating dispositions. Same-event and same-owner groups may overlap.
        // A repeated correction must still hold the original even if both copies agree.
        var groups = Enumerable.Range(0, rows.Count)
            .SelectMany(i => new[] { rows[i].Identity!.EventKey, rows[i].Identity!.OwnerId?.ToString("D") }
                .Where(k => k != null).Select(k => (Key: k, Index: i)))
            .GroupBy(x => x.Key).Where(g => g.Count() > 1);
        var repeated = new HashSet<int>();
        var conflicts = new HashSet<int>();
        var invalidLinks = new HashSet<int>();
        foreach (var group in groups)
        {
            var first = rows[group.First().Index];
            // A single new alias cannot be reserved against two owners or competing predecessors.
            var competing = group.Any(x => rows[x.Index].Identity!.OwnerId != first.Identity!.OwnerId)
                || group.Select(x => rows[x.Index]).Where(r => r.CorrectsSourceEventId != null)
                    .GroupBy(r => r.SourceEventId).Any(g => g.Select(r => r.CorrectsSourceEventId).Distinct().Count() > 1);
            var conflict = group.Any(x => Differences(first, rows[x.Index]).Length > 0 ||
                first.Identity!.Disposition != rows[x.Index].Identity!.Disposition);
            foreach (var x in group)
            {
                repeated.Add(x.Index);
                if (competing)
                    invalidLinks.Add(x.Index);
                if (conflict)
                    conflicts.Add(x.Index);
            }
        }

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var identity = row.Identity!;
            if (invalidLinks.Contains(i))
            {
                identity = identity with
                {
                    Disposition = "InvalidPredecessor",
                    OwnerId = null,
                    Revision = 0,
                    EventKey = null,
                    PriorEvidenceRoute = null,
                    Differences = null
                };
            }
            else if (repeated.Contains(i))
            {
                if (identity.Disposition is "New" or "Repeat" ||
                    conflicts.Contains(i) && identity.Disposition is "AttributionConflict" or "EconomicConflict" or "OperationConflict")
                    identity = identity with { Disposition = conflicts.Contains(i) ? "InFileConflict" : "InFileRepeat" };
                else
                {
                    var duplicate = Issue("servicer-statement.event-conflict", "Error",
                        "Multiple rows refer to this receipt. Resolve the existing issue and every occurrence.", row.RowId, "sourceEventId");
                    issues.Add(duplicate);
                    row = row with { Issues = [.. row.Issues ?? [], duplicate] };
                }
            }

            if (identity.Disposition == "New")
                continue;
            var (code, action) = identity.Disposition switch
            {
                "Forbidden" => ("scope-forbidden", "The prior receipt is outside this scope."),
                "InvalidPredecessor" => ("invalid-predecessor", "Supply an authorized, unambiguous predecessor."),
                "Repeat" => ("duplicate-row", "This receipt was already imported. Inspect the original application."),
                "SupersededReplay" => ("superseded", "This delivery matches a superseded revision."),
                "InFileRepeat" or "InFileConflict" => ("event-conflict", "Correct every occurrence of this event in the file."),
                "OutcomeUnknown" => ("apply-outcome-unknown", "Resolve the prior attempt before any correction."),
                "IdentityReview" when history.LegacyCoverage && identity.EventKey != null =>
                    ("identity-review", "Reconcile earlier remittances and verify independent receipt evidence before applying."),
                "IdentityReview" => ("identity-review", "Verify independent receipt evidence or link to the original."),
                "AppliedCorrection" => ("applied-correction", "Inspect the posted payment for separately governed reversal and rebook."),
                "AttributionConflict" => ("attribution-change", "Review the proposed facility change."),
                "EconomicConflict" => ("facts-change", "Review the revised financial facts."),
                "OperationConflict" when identity.Differences?.Contains("termsVersion") == true =>
                    ("operation-change", "Review the amended loan terms before accepting a replacement for this receipt."),
                _ => ("operation-change", "Review the proposed servicing command.")
            };
            var issue = Issue($"servicer-statement.{code}", "Error", action, row.RowId, "sourceEventId");
            issues.Add(issue);
            rows[i] = row with
            {
                Status = identity.Disposition == "Repeat" ? ServicerStatementRowStatus.Duplicate : ServicerStatementRowStatus.Rejected,
                Identity = identity with { NextAction = action },
                Issues = [.. row.Issues ?? [], issue]
            };
        }
    }
}
