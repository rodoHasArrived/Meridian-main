using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;
using Meridian.Storage.Store;

namespace Meridian.FinancialOperations.Reconciliation;

public sealed record CoveragePeriod(string TenantId, string CompanyId, StatementAccountingScope Scope, DateOnly PeriodStart = default);

public sealed record ExpectedSource(Guid AccountId, string Institution, string ExternalAccountId,
    string Dataset, DateOnly Start, DateOnly End, DateTimeOffset DeadlineUtc,
    string? MappingFingerprint = null, string? ScheduleId = null);

public sealed record CoverageExpectation(CoveragePeriod Period, ExpectedSource Source, string Actor, DateTimeOffset CreatedUtc,
    string? ConnectorId = null, string? MappingProfileId = null);

public sealed record CoverageDelivery(string ImportId, DateOnly Start, DateOnly End, DateTimeOffset ReceivedUtc,
    string? MappingFingerprint, string EvidenceHash, bool Complete, string? ConnectorId,
    IReadOnlyList<string> ActivityIds, int Pages, string? LastEventId);

public sealed record CoverageDisposition(string ExceptionId, string Actor, string Rationale, DateTimeOffset AcceptedUtc)
{
    public string Id => SourceCoverage.Hash(new { ExceptionId, Actor, Rationale, AcceptedUtc });
}

public sealed record CoverageException(string Id, string Kind, DateOnly Start, DateOnly End, CoverageDisposition? Disposition);
public sealed record CoverageRow(CoverageExpectation Expectation, IReadOnlyList<CoverageDelivery> Deliveries,
    IReadOnlyList<CoverageException> Exceptions);
public sealed record CoverageSnapshot(string Id, CoveragePeriod Period, Guid SelectedAccount, IReadOnlyList<CoverageRow> Rows)
{
    public bool AccountDeclared => Rows.Any(r => r.Expectation.Source.AccountId == SelectedAccount);
    public bool Complete => AccountDeclared && Rows.All(r => r.Exceptions.Count == 0);
    public bool CanClose => AccountDeclared && Rows.All(r => r.Exceptions.All(e => e.Disposition != null));
    public string[] References => [$"coverage:{Id}", .. Rows.SelectMany(r => r.Exceptions)
        .Where(e => e.Disposition != null).Select(e => $"coverage-disposition:{e.Disposition!.Id}")];
}

public interface ISourceCoverageReader
{
    Task<CoverageSnapshot?> ReadAsync(CloseReadinessScopeDto scope, string? tenant, string? company, CancellationToken ct);
}

public static class SourceCoverage
{
    internal static string Hash<T>(T value) => Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(value));

    public static CoverageRow Evaluate(CoverageExpectation expectation, IEnumerable<CoverageDelivery> evidence,
        bool bindingMatches, DateTimeOffset now, IReadOnlyList<CoverageDisposition> dispositions)
    {
        var source = expectation.Source;
        var deliveries = evidence.Where(d => d.Start <= source.End && d.End >= source.Start)
            .OrderBy(d => d.Start).ThenBy(d => d.ImportId, StringComparer.Ordinal).ToArray();
        var issues = new List<CoverageException>();
        var version = Hash(new { expectation, deliveries, bindingMatches });
        void Add(string kind, DateOnly start, DateOnly end)
        {
            var id = Hash(new { version, kind, start, end });
            if (!issues.Any(e => e.Id == id))
                issues.Add(new(id, kind, start, end, dispositions.SingleOrDefault(d => d.ExceptionId == id)));
        }

        if (!bindingMatches)
            Add("ChangedMapping", source.Start, source.End);
        if (deliveries.Length == 0)
            Add("MissingAccount", source.Start, source.End);

        var next = source.Start.DayNumber;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var mapping = source.MappingFingerprint ?? deliveries.FirstOrDefault()?.MappingFingerprint;
        foreach (var delivery in deliveries)
        {
            var start = delivery.Start < source.Start ? source.Start : delivery.Start;
            var end = delivery.End > source.End ? source.End : delivery.End;
            if (delivery.MappingFingerprint != mapping)
            {
                Add("ChangedMapping", start, end);
                continue;
            }
            if (!delivery.Complete)
            {
                Add("IncompletePages", start, end);
                continue;
            }
            if (delivery.ReceivedUtc > source.DeadlineUtc || delivery.ReceivedUtc > now)
                Add("StaleSource", start, end);
            if (delivery.ActivityIds.Count(id => !seen.Add(id)) > 0)
                Add("Overlap", start, end);
            if (start.DayNumber > next)
                Add("Gap", DateOnly.FromDayNumber(next), start.AddDays(-1));
            if (start.DayNumber < next)
                Add("Overlap", start, DateOnly.FromDayNumber(Math.Min(end.DayNumber, next - 1)));
            next = Math.Max(next, end.DayNumber + 1);
        }
        if (next <= source.End.DayNumber)
            Add("Gap", DateOnly.FromDayNumber(next), source.End);
        if (now > source.DeadlineUtc && issues.Any(i => i.Kind == "Gap"))
            Add("StaleSource", source.Start, source.End);
        return new(expectation, deliveries, issues);
    }

    public static CoverageSnapshot Snapshot(CoveragePeriod period, Guid account, IEnumerable<CoverageRow> rows)
    {
        var ordered = rows.OrderBy(r => Hash(r.Expectation), StringComparer.Ordinal).ToArray();
        return new(Hash(new { period, account, ordered }), period, account, ordered);
    }
}

public sealed record CoverageRegister(CoverageExpectation[] Expectations, CoverageDisposition[] Dispositions,
    CoverageSnapshot[] Snapshots);

public sealed class SourceCoverageStore(string root) : JsonFileSnapshotStore<CoverageRegister>(
    Path.Combine(root, "reconciliation", "source-coverage.json"), new JsonSerializerOptions(JsonSerializerDefaults.Web))
{
    protected override CoverageRegister CreateEmptySnapshot() => new([], [], []);

    protected override CoverageRegister OnSnapshotLoaded(CoverageRegister snapshot)
    {
        foreach (var retained in snapshot.Snapshots)
        {
            if (retained.Id != SourceCoverage.Snapshot(retained.Period, retained.SelectedAccount, retained.Rows).Id)
                throw new InvalidDataException("Retained coverage evidence failed verification.");
        }
        return snapshot;
    }

    public Task<CoverageRegister> LoadAsync(CancellationToken ct) => ReadSnapshotAsync(s => s, ct);

    public Task DeclareAsync(CoverageExpectation item, CancellationToken ct) => UpdateSnapshotAsync(s =>
        s.Expectations.Any(e => e.Period == item.Period && e.Source == item.Source)
            ? s : s with { Expectations = [.. s.Expectations, item] }, ct);

    public Task RetainAsync(CoverageSnapshot snapshot, CancellationToken ct) => UpdateSnapshotAsync(s =>
        s.Snapshots.Any(x => x.Id == snapshot.Id) ? s : s with { Snapshots = [.. s.Snapshots, snapshot] }, ct);

    public Task AcceptAsync(CoverageSnapshot snapshot, string exceptionId, string actor, string rationale, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(rationale);
        if (!snapshot.Rows.Any(r => r.Exceptions.Any(e => e.Id == exceptionId && e.Disposition == null)))
            throw new InvalidOperationException("Refresh source coverage before accepting an outstanding exception.");
        return UpdateSnapshotAsync(s => s.Dispositions.Any(d => d.ExceptionId == exceptionId)
            ? s : s with { Dispositions = [.. s.Dispositions, new(exceptionId, actor, rationale, DateTimeOffset.UtcNow)] }, ct);
    }
}
