using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

/// <summary>Synthetic balanced postings; expected financial results are asserted independently.</summary>
internal static class PostedBalanceExplanationFixture
{
    internal static readonly Guid BookId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    internal static readonly Guid PriorPeriodId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    internal static readonly Guid CurrentPeriodId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    internal static readonly DateTimeOffset Cutoff = new(2026, 4, 1, 0, 0, 0, TimeSpan.Zero);

    internal static LedgerJournalEntryRecord Record(decimal amount, string? activity = "CouponIncome",
        bool prior = false, bool evidence = true, LedgerAccountType type = LedgerAccountType.Asset,
        Guid? securityId = null, string? symbol = null, string? accountId = "account-a", long sequence = 1)
    {
        var id = Guid.NewGuid();
        var at = new DateTimeOffset(2026, prior ? 2 : 3, 10, 0, 0, 0, TimeSpan.Zero);
        const string description = "Synthetic retained posting; description does not classify a coupon";
        var debitNormal = type is LedgerAccountType.Asset or LedgerAccountType.Expense;
        var debit = debitNormal == (amount > 0m) ? Math.Abs(amount) : 0m;
        var credit = debit == 0m ? Math.Abs(amount) : 0m;
        var line = new LedgerEntry(Guid.NewGuid(), id, at, new("Selected account", type, symbol, accountId, securityId),
            debit, credit, description);
        var offset = new LedgerEntry(Guid.NewGuid(), id, at, new("Offset account", LedgerAccountType.Equity),
            credit, debit, description);
        var references = evidence ? new[]
        {
            new JournalEvidenceReference($"synthetic:{id:D}", $"evidence://synthetic/{id:D}", "Statement", "Synthetic",
                at.AddHours(-1), "synthetic-preparer", ContentHash: new string('a', 64), ReviewStatus: "Unreviewed")
        } : [];
        var metadata = new JournalEntryMetadata(ActivityType: activity,
            SecurityId: securityId, EffectiveDate: DateOnly.FromDateTime(at.UtcDateTime), EvidenceReferences: references);
        return new(new JournalEntry(id, at, description, [line, offset], metadata), Guid.NewGuid(),
            prior ? PriorPeriodId : CurrentPeriodId, null, null, sequence, at.AddMinutes(1),
            RuleId: "synthetic-rule", RuleVersion: "1", SourceEventId: Guid.NewGuid());
    }

    internal static IReadOnlyList<LedgerJournalEntryDto> Project(IReadOnlyList<LedgerJournalEntryRecord> records)
        => records.Select(record => new LedgerJournalEntryDto(record.Entry.JournalEntryId, record.PeriodId, BookId,
            record.AggregateId, record.CommandId, record.CorrelationId, record.GlobalSequence, record.CreatedAt,
            record.Entry.Timestamp, record.Entry.Description, record.Entry.Lines.Sum(line => line.Debit),
            record.Entry.Lines.Sum(line => line.Credit), record.Entry.IsBalanced,
            record.Entry.Lines.Select(line => new LedgerJournalEntryLineDto(line.EntryId, line.JournalEntryId,
                line.Timestamp, line.Account.Name, line.Account.AccountType.ToString(), line.Account.Symbol,
                line.Account.FinancialAccountId, line.Debit, line.Credit, line.Description,
                LedgerEndpoints.ResolveLineDimensions(record, line))
            { SecurityId = line.Account.SecurityId }).ToArray(), record.AccountingBasis,
            record.AccountingPolicyId, record.AccountingPolicyVersion, record.RuleId, record.RuleVersion,
            record.SourceEventId, record.SourceJournalEntryId, record.PostingKind)).ToArray();

    internal static PostedPeriodComparisonDto Comparison(IReadOnlyList<LedgerJournalEntryRecord> current,
        IReadOnlyList<LedgerJournalEntryRecord> prior, PostedComparisonMeasureDto measure = PostedComparisonMeasureDto.ClosingBalances)
        => new("Ready", null, Cutoff, Cutoff, BookId, "synthetic-fund", "Synthetic book", AccountingBasisKindDto.Primary,
            "USD", "legacy-v1", "legacy-v1", Range(CurrentPeriodId, 3), Range(PriorPeriodId, 2),
            PostedPeriodComparisonService.CompareLines(Project(current), Project(prior)),
            current.Select(row => row.Entry.JournalEntryId).Order().ToArray(),
            prior.Select(row => row.Entry.JournalEntryId).Order().ToArray(),
            Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new { current, prior, measure })), null, measure);

    internal static string AccountKey(PostedPeriodComparisonDto comparison)
        => Assert.Single(comparison.Lines, line => line.AccountName == "Selected account").AccountKey;

    private static PostedPeriodComparisonRangeDto Range(Guid id, int month)
        => new(id, $"2026-{month:D2}", new(2026, month, 1), new(2026, month, DateTime.DaysInMonth(2026, month)),
            new(2026, month, 1), new(2026, month, DateTime.DaysInMonth(2026, month)), false, "HardClosed");
}
