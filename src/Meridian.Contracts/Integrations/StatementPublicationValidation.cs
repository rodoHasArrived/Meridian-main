using Meridian.Contracts.FundStructure;

namespace Meridian.Contracts.Integrations;

/// <summary>Guard the stored plan on both sides of a crash or a recovery request.</summary>
public static class StatementPublicationValidation
{
    public static void Verify(StatementPublicationPlan plan)
    {
        _ = plan.Scope.Key;
        if (plan.BatchId == Guid.Empty || plan.StatementDate == default || plan.Revision <= 0 ||
            plan.ProfileVersion <= 0 || string.IsNullOrWhiteSpace(plan.BankName) ||
            string.IsNullOrWhiteSpace(plan.ProfileId) || string.IsNullOrWhiteSpace(plan.Connector) ||
            !IsDigest(plan.SourceDigest) || !IsDigest(plan.NormalizedDigest) || !IsDigest(plan.ProfileDigest) ||
            plan.Rows.Count == 0 || plan.Counts.Received != plan.Rows.Count || !plan.Counts.Balanced ||
            plan.Counts.Pending != 0 || plan.Counts.Removed != 0 || plan.Counts.Posted != 0)
            throw new InvalidDataException("The bank statement identity or control counts are incomplete.");

        var ordinals = new HashSet<int>();
        var identities = new HashSet<Guid>();
        var sequences = new HashSet<int>();
        var originals = new Dictionary<int, StatementPublicationRow>();
        var lines = new List<BankStatementLineDto>();
        decimal? balance = null;
        var observationCount = 0;
        int quarantined = 0, duplicates = 0, excluded = 0;
        foreach (var row in plan.Rows)
        {
            if (row.Ordinal <= 0 || !ordinals.Add(row.Ordinal) || !IsDigest(row.RowDigest) ||
                (row.Outcome == StatementSourceOutcome.Movement) != (row.Line is not null) ||
                (row.Outcome == StatementSourceOutcome.Balance) != row.Balance.HasValue ||
                (row.Outcome == StatementSourceOutcome.Duplicate) != row.DuplicateOf.HasValue)
                throw new InvalidDataException("A statement row has inconsistent authority or source identity.");
            switch (row.Outcome)
            {
                case StatementSourceOutcome.Movement:
                    var line = row.Line!;
                    if (line.LineId == Guid.Empty || !identities.Add(line.LineId) ||
                        line.AccountId != plan.Scope.AccountId || line.BatchId != plan.BatchId ||
                        line.LineSequence is not > 0 || !sequences.Add(line.LineSequence.Value) ||
                        line.StatementAsOfDate != plan.StatementDate || line.StatementRevision != plan.Revision ||
                        line.IsTransactionFeed == true || line.Currency != plan.Scope.Currency ||
                        line.TransactionDate == default || line.TransactionDate > plan.StatementDate ||
                        line.ValueDate == default || !BankStatementLineDto.CanRetainAmount(line.Amount) ||
                        line.ClosingBalance is { } amount && !BankStatementLineDto.CanRetainAmount(amount))
                        throw new InvalidDataException("A bank movement is outside the admitted statement.");
                    lines.Add(line);
                    originals.Add(row.Ordinal, row);
                    break;
                case StatementSourceOutcome.Balance:
                    if (++observationCount > 1 || !BankStatementLineDto.CanRetainAmount(row.Balance!.Value))
                        throw new InvalidDataException("A bank statement must have at most one exact closing observation.");
                    balance = row.IsAvailableBalance ? null : row.Balance;
                    break;
                case StatementSourceOutcome.Duplicate:
                    if (!originals.TryGetValue(row.DuplicateOf!.Value, out var original) ||
                        original.Ordinal >= row.Ordinal || original.RowDigest != row.RowDigest ||
                        string.IsNullOrWhiteSpace(original.ExternalId) || original.ExternalId != row.ExternalId)
                        throw new InvalidDataException("An identical duplicate must reference its original source identity.");
                    duplicates++;
                    break;
                case StatementSourceOutcome.Quarantined:
                case StatementSourceOutcome.Excluded:
                    if (string.IsNullOrWhiteSpace(row.Reason))
                        throw new InvalidDataException("An omitted statement row requires a reason.");
                    if (row.Outcome == StatementSourceOutcome.Excluded)
                    {
                        originals.Add(row.Ordinal, row);
                        excluded++;
                    }
                    else
                        quarantined++;
                    break;
                default:
                    throw new InvalidDataException("Unknown statement outcome.");
            }
        }

        var terminal = lines.MaxBy(line => line.LineSequence)?.ClosingBalance;
        if (new FinancialImportCounts(plan.Rows.Count, lines.Count + observationCount, duplicates,
                quarantined, excluded) != plan.Counts ||
            plan.ClosingBalance != (plan.IsComplete ? balance ?? terminal : null) ||
            plan.IsComplete && balance.HasValue && lines.Count > 0 && balance != terminal ||
            !TryTotal(lines.Select(l => l.Amount), true, out var inflows) || inflows != plan.Inflows ||
            !TryTotal(lines.Select(l => l.Amount), false, out var outflows) || outflows != plan.Outflows)
            throw new InvalidDataException("Statement outcomes, totals or closing authority differ from the retained rows.");
    }

    // Accumulate six-place units before converting back. Decimal addition can round long before it overflows.
    public static bool TryTotal(IEnumerable<decimal> amounts, bool positive, out decimal result)
    {
        const int scale = 1_000_000;
        Int128 total = 0;
        result = 0;
        foreach (var amount in amounts)
        {
            if (!BankStatementLineDto.CanRetainAmount(amount))
                return false;
            if ((amount > 0) == positive)
                total += (Int128)(Math.Abs(amount) * scale);
        }
        var whole = (decimal)(total / scale);
        var fraction = (decimal)(total % scale) / scale;
        result = whole + fraction;
        return result - whole == fraction;
    }

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}
