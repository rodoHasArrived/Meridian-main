using System.Text.Json.Serialization;
using Meridian.Contracts.Accounting.Lots;
using Meridian.FinancialOperations.Reconciliation;

namespace Meridian.FinancialOperations.AccountingClassification;

/// <summary>Explicit operator action on one exact accepted revision. Exclusion needs a second decision.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ClassificationReviewAction>))]
public enum ClassificationReviewAction { Adjudicate, Reject, RequestExclusion, ApproveExclusion }

public sealed record ClassificationReview(
    Guid PeriodId, AcceptedFinancialTransaction Source, string PolicyId,
    ClassificationReviewAction Action, StatementTreatment? Treatment,
    ShortCarryInstruction? ShortCarry = null, Guid? CounterpartyAccountId = null,
    string? CounterpartyEconomicId = null, Guid? RelatedJournalEntryId = null,
    string? PositionRunId = null, string? CounterpartyRevisionId = null,
    // Set only when the person who asked for an exclusion also approved it in a single-person book.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SelfAttested = false);

public sealed record RecognitionLine(string AccountName, string? FinancialAccountId, string? Symbol,
    Guid? SecurityId, decimal Debit, decimal Credit, string AccountPath, string AccountType);

/// <summary>The durable reservation made before the first workbench call, including evidence to resume it.</summary>
public sealed record StatementRecognition(
    Guid PeriodId, AcceptedFinancialTransaction Source, StatementTreatment Treatment,
    Guid? RuleId, int? RuleRevision, string Key, Guid JournalEntryId,
    IReadOnlyList<RecognitionLine> Lines, IReadOnlyList<string> EvidenceLinks, string PolicyId,
    string PolicyVersion, string ChartVersion, string Explanation,
    Guid PrimaryAccountId, string FundProfileId, Guid LedgerBookId, Guid OrganizationId,
    Guid? RelatedJournalEntryId = null);

/// <summary>Exactly one event is appended per command and account, including paired transfers.</summary>
public sealed record ClassificationChange(
    Guid CommandId, string RequestDigest, string Actor, DateTimeOffset RecordedAtUtc,
    string Rationale, string EvidenceId,
    IReadOnlyList<AccountingRuleRevision>? Rules = null, ClassificationReview? Review = null,
    StatementRecognition? Claim = null, Guid? EnrolledPeriod = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SeparateActivity? Separate = null)
{
    public void Validate()
    {
        if (CommandId == Guid.Empty || string.IsNullOrWhiteSpace(RequestDigest) || RecordedAtUtc == default ||
            (Rules is { Count: > 0 } ? 1 : 0) + (Review is null ? 0 : 1) + (Claim is null ? 0 : 1)
                + (EnrolledPeriod is not null && EnrolledPeriod != Guid.Empty ? 1 : 0)
                + (Separate is { Others.Count: > 0 } ? 1 : 0) != 1)
            throw new ArgumentException("A scoped, single-purpose classification change is required.");
        AccountingRuleBook.Text(Actor, 256);
        AccountingRuleBook.Text(Rationale, 512);
        AccountingRuleBook.Text(EvidenceId, 512);
    }
}

/// <summary>Exact immutable prefix of an account's event log. A change in any assumption invalidates the version.</summary>
public sealed record ClassificationHistory(ClassificationSubject Subject, IReadOnlyList<ClassificationChange> Changes)
{
    public int Version => Changes.Count;

    public IReadOnlyList<AccountingRuleRevision> Rules => Changes.SelectMany(c => c.Rules ?? [])
        .GroupBy(r => (r.RuleId, r.Revision)).Select(g => g.Last()).ToArray();

    public ClassificationChange? Existing(Guid commandId, string requestDigest, string actor)
    {
        var existing = Changes.SingleOrDefault(c => c.CommandId == commandId);
        if (existing is not null && (existing.RequestDigest != requestDigest || existing.Actor != actor))
            throw new InvalidOperationException("This command already identifies another classification decision.");
        return existing;
    }
}

public sealed record ClassificationAppend(ClassificationSubject Subject, int ExpectedVersion,
    ClassificationChange Change, Guid? OpenPeriodId = null);

public interface IClassificationStore
{
    Task<ClassificationHistory> ReadAsync(ClassificationSubject subject, CancellationToken ct);

    /// <summary>Atomically append one or more new decisions to exactly the observed account histories.</summary>
    Task AppendAsync(IReadOnlyList<ClassificationAppend> changes, CancellationToken ct);
}
