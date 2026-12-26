using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>One provider account in one exact accounting period, verified by the intake and close authorities.</summary>
public sealed record FinancialImportSubject(string TenantId, string CompanyId, CloseReadinessScopeDto Scope,
    DateOnly Start, DateOnly End, string Institution, string ExternalAccountId, string SourceKind,
    string? ToleranceProfileId = null)
{
    [JsonIgnore]
    public string AccountKey => AccountKeyFor(TenantId, CompanyId, Scope.FundAccountId!.Value);

    internal static string AccountKeyFor(string tenant, string company, Guid account) =>
        FinancialImportJournal.Hash(new
        {
            tenant = tenant.Trim().ToLowerInvariant(),
            company = company.Trim().ToLowerInvariant(),
            account
        });

    internal FinancialImportSubject Normalize()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(TenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(CompanyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ExternalAccountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(Institution);
        ArgumentException.ThrowIfNullOrWhiteSpace(SourceKind);
        if (Scope is null || !Guid.TryParse(Scope.FundProfileId, out var fund) || fund == Guid.Empty
            || !Guid.TryParse(Scope.PeriodId, out var period) || period == Guid.Empty
            || !Guid.TryParse(Scope.EntityId, out var entity) || entity == Guid.Empty
            || Scope.LedgerBookId is not Guid book || book == Guid.Empty
            || Scope.FundAccountId is not Guid account || account == Guid.Empty
            || Start == default || End < Start || End == DateOnly.MaxValue
            || Institution.Length > 256 || ExternalAccountId.Length > 256 || SourceKind.Trim().ToLowerInvariant() is not ("broker" or "custodian")
            || ToleranceProfileId?.Length > 256)
            throw new ArgumentException("Select the exact fund, entity, account, ledger book and accounting period.");
        return this with
        {
            TenantId = TenantId.Trim().ToLowerInvariant(),
            CompanyId = CompanyId.Trim().ToLowerInvariant(),
            Scope = new(fund.ToString("D"), book, account, entity.ToString("D"), period.ToString("D")),
            Institution = Institution.Trim(),
            ExternalAccountId = ExternalAccountId.Trim(),
            SourceKind = SourceKind.Trim().ToLowerInvariant(),
            ToleranceProfileId = string.IsNullOrWhiteSpace(ToleranceProfileId) ? null : ToleranceProfileId.Trim()
        };
    }

    internal StatementFetchAuthorizationCommand Authorization() =>
        new(TenantId, CompanyId, Scope.FundAccountId!.Value.ToString("D"), ExternalAccountId, Institution, Start, End,
            new StatementAccountingScope(Scope.FundProfileId!, Scope.LedgerBookId!.Value, Guid.Parse(Scope.PeriodId!), End));

    internal bool SameSource(FinancialImportSubject other) =>
        Scope == other.Scope && StringComparer.OrdinalIgnoreCase.Equals(Institution, other.Institution)
        && StringComparer.OrdinalIgnoreCase.Equals(ExternalAccountId, other.ExternalAccountId);
}

[JsonConverter(typeof(JsonStringEnumConverter<FinancialBatchStatus>))]
public enum FinancialBatchStatus
{
    Created, Receiving, Staged, Validating, NeedsAttention, Complete, Publishing, Interrupted, Accepted, Superseded, Cancelled
}

/// <summary>The provider or file coverage is independent of the ledger-period boundaries.</summary>
public sealed record FinancialImportSegment(string Id, string Name, string ConnectorId, string? MappingProfileId,
    string MappingRevision, string Format, DateOnly Start, DateOnly End, string SourceDigest,
    string CanonicalDigest, int Records, int RetainedRows, int Pages, string? LastEventId, DateTimeOffset StagedAt,
    string? ReplacedBy = null, FinancialProviderDelivery? Provider = null);

public sealed record FinancialProviderDelivery(string ScheduleId, long Version, DateTimeOffset RetrievedAt,
    string CanonicalDigest, FinancialImportReceipt Receipt);

public sealed record FinancialBatchTransition(long Version, FinancialBatchStatus Status, string Actor,
    DateTimeOffset At, string Action, string? Evidence);

/// <summary>Independent control totals. A null symbol denotes cash, a symbol denotes position quantity.</summary>
public sealed record FinancialImportControl(string Currency, string? Symbol, decimal Opening, decimal Closing,
    string Evidence, decimal? GrossIncrease = null, decimal? GrossDecrease = null, int? Count = null);

public sealed record FinancialImportControlResult(string Currency, string? Symbol, decimal Increase, decimal Decrease,
    int Count, decimal? ReportedClosing, decimal? Residual, string? Issue, decimal? ReportedOpening = null);

public sealed record FinancialRowDecision(string CandidateId, string Decision, string Rationale);
public sealed record FinancialRowReview(string CandidateId, string Decision, string Rationale, string Actor,
    DateTimeOffset At);

public sealed record FinancialImportFinding(string Code, string Message, string? CandidateId = null,
    string? SegmentId = null, int? SourceRow = null, StatementCanonicalRecord? Incoming = null,
    StatementCanonicalRecord? Prior = null);

/// <summary>Small journal summary. Detailed evidence and the full ordered selection are content-addressed.</summary>
public sealed record FinancialImportAssessment(string SelectionDigest, string PopulationId, int Included, int Duplicates,
    int Corrections, int Excluded, FinancialImportFinding[] Findings, FinancialImportControlResult[] Totals,
    FinancialImportControl[] Controls);

public sealed record FinancialImportReceipt(string RunId, Guid OperationsWorkflowId,
    string? ReportingWorkflowId, string? ReconciliationRoute, DateTimeOffset AcceptedAt,
    StatementCloseHandoffDto? CloseHandoff = null);

public sealed record FinancialImportBatch(Guid BatchId, FinancialImportSubject Subject, long Version,
    FinancialBatchStatus Status, FinancialImportSegment[] Segments, FinancialRowReview[] Reviews,
    FinancialBatchTransition[] History, FinancialImportAssessment? Assessment = null,
    FinancialImportReceipt? Receipt = null, Guid? Supersedes = null)
{
    /// <summary>Present on a read-only history response after period close. Never stored in the journal.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsReadOnly { get; init; }

    internal static FinancialImportBatch Create(Guid id, FinancialImportSubject subject, Guid? supersedes, string actor) =>
        new(id, subject, 1, FinancialBatchStatus.Created, [], [],
            [new(1, FinancialBatchStatus.Created, actor, DateTimeOffset.UtcNow, "Create", null)], Supersedes: supersedes);

    internal FinancialImportBatch Next(FinancialBatchStatus status, string actor, string action, string? evidence = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var allowed = (Status, status) switch
        {
            (FinancialBatchStatus.Accepted, FinancialBatchStatus.Superseded) => true,
            (FinancialBatchStatus.Publishing, FinancialBatchStatus.Accepted or FinancialBatchStatus.Interrupted or FinancialBatchStatus.Publishing) => true,
            (FinancialBatchStatus.Interrupted, FinancialBatchStatus.Publishing) => true,
            (FinancialBatchStatus.Complete, FinancialBatchStatus.Publishing) => true,
            (FinancialBatchStatus.Publishing or FinancialBatchStatus.Interrupted
                or FinancialBatchStatus.Accepted or FinancialBatchStatus.Superseded or FinancialBatchStatus.Cancelled, _) => false,
            (_, FinancialBatchStatus.Receiving or FinancialBatchStatus.Cancelled) => true,
            (FinancialBatchStatus.Receiving, FinancialBatchStatus.Staged or FinancialBatchStatus.NeedsAttention) => true,
            (FinancialBatchStatus.Validating, FinancialBatchStatus.NeedsAttention or FinancialBatchStatus.Complete) => true,
            (_, FinancialBatchStatus.Validating) when Segments.Length > 0 => true,
            _ => false
        };
        if (!allowed)
            throw new InvalidOperationException($"Cannot move a {Status} batch to {status}. Refresh the batch history.");

        var version = checked(Version + 1);
        return this with
        {
            Status = status,
            Version = version,
            History = [.. History, new(version, status, actor, DateTimeOffset.UtcNow, action, evidence)]
        };
    }
}

/// <summary>Serialized only within the account's durable compare-and-swap boundary.</summary>
internal sealed record FinancialImportJournal(long Revision, FinancialImportBatch[] Batches)
{
    public static string Hash<T>(T item) => Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(item));

    public FinancialImportBatch Get(FinancialImportSubject subject, Guid id, long version)
    {
        var current = Batches.SingleOrDefault(b => b.BatchId == id && b.Subject == subject)
            ?? throw new InvalidOperationException("No batch found for the selected financial scope.");
        if (current.Version != version)
            throw new InvalidOperationException("The financial import changed. Refresh before continuing.");
        return current;
    }
}
