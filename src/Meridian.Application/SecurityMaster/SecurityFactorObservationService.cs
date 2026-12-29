using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>Outcome of recording a factor observation.</summary>
public sealed record SecurityFactorObservationResult(
    SecurityFactorObservationRecord Observation,
    bool IsRestatement,
    decimal? PriorFactor)
{
    public Guid? PriorObservationId { get; init; }
    public string CaseStatus { get; init; } = "NotRequired";
}

/// <summary>The append succeeded. Reconcile this ID instead of resubmitting the observation.</summary>
public sealed class FactorCaseDeliveryException(SecurityFactorObservationRecord observation, Exception inner)
    : Exception("Factor retained. Case delivery is unconfirmed. Inspect and recover by observation ID.", inner)
{
    public SecurityFactorObservationRecord Observation { get; } = observation;
}

public sealed record FactorRecoveryItem(SecurityFactorTransition Transition, string Status, Guid? CaseId, DateTimeOffset? SlaDueAt);

public sealed record FactorRecoveryPage(Guid SecurityId, IReadOnlyList<FactorRecoveryItem> Items, Guid? NextStartId)
{
    public int MissingCases => Items.Count(item => item.Status == "Missing");
}

/// <summary>Records pool factors and projects immutable restatement events into the global review queue.</summary>
public sealed class SecurityFactorObservationService
{
    public const string FactorRestatementCategory = "FactorRestatement";
    private const int RestatementSlaDays = 2;
    public const int MaxPageSize = 100;

    private readonly ISecurityFactorObservationStore _observations;
    private readonly ISecurityMasterExceptionCaseStore? _cases;

    public SecurityFactorObservationService(ISecurityFactorObservationStore observations, ISecurityMasterExceptionCaseStore? cases = null)
    {
        _observations = observations ?? throw new ArgumentNullException(nameof(observations));
        _cases = cases;
    }

    public async Task<SecurityFactorObservationResult> RecordAsync(
        Guid securityId, DateOnly effectiveDate, decimal factor, string source, string? evidenceRef, string actor, CancellationToken ct = default)
    {
        var recorded = await _observations.RecordAsync(securityId, effectiveDate, factor, source, evidenceRef, actor, ct).ConfigureAwait(false);
        try
        {
            var result = await RecoverAsync(securityId, recorded.ObservationId, ct).ConfigureAwait(false);
            return result ?? throw new InvalidOperationException("The retained observation could not be read.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw new FactorCaseDeliveryException(recorded, ex);
        }
    }

    /// <summary>Replay exactly one retained ID. Never append, amend terms, close cases or post a paydown.</summary>
    public async Task<SecurityFactorObservationResult?> RecoverAsync(Guid securityId, Guid observationId, CancellationToken ct = default)
    {
        var transition = (await _observations.ReadTransitionsAsync(securityId, observationId, 1, ct).ConfigureAwait(false)).SingleOrDefault();
        if (transition is null)
            return null;
        var status = "NotRequired";
        if (transition.IsRestatement)
        {
            var cases = _cases ?? throw new InvalidOperationException("The exception queue is unavailable.");
            var created = await cases.EnsureOnceAsync(observationId, Case(transition), DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
            status = created ? "Opened" : "AlreadyRecorded";
        }

        return new(transition.Observation, transition.IsRestatement, transition.PriorFactor)
        {
            PriorObservationId = transition.PriorObservationId,
            CaseStatus = status
        };
    }

    /// <summary>Inspect one page without opening or refreshing cases. Resume at the first unreturned ID.</summary>
    public async Task<FactorRecoveryPage?> InspectAsync(Guid securityId, Guid? startId, int take, CancellationToken ct = default)
    {
        if (take is < 1 or > MaxPageSize)
            throw new ArgumentOutOfRangeException(nameof(take));
        var rows = await _observations.ReadTransitionsAsync(securityId, startId, take + 1, ct).ConfigureAwait(false);
        if (startId.HasValue && rows.Count == 0)
            return null;
        var page = rows.Take(take).ToArray();
        var keys = page.Where(row => row.IsRestatement).Select(row => row.Observation.ObservationId).ToArray();
        var cases = _cases ?? throw new InvalidOperationException("The exception queue is unavailable.");
        IReadOnlyList<SecurityMasterExceptionCase> existing = keys.Length == 0 ? [] :
            await cases.FindEventsAsync(securityId, FactorRestatementCategory, keys, ct).ConfigureAwait(false);
        var byKey = existing.OrderByDescending(c => c.Status == SecurityMasterExceptionCaseStatus.Open)
            .ThenByDescending(c => c.OpenedAt).ToLookup(c => Guid.Parse(c.CaseKey[^36..]));
        var items = page.Select(row =>
        {
            if (!row.IsRestatement)
                return new FactorRecoveryItem(row, "NotRequired", null, null);
            var found = byKey[row.Observation.ObservationId].FirstOrDefault();
            return new FactorRecoveryItem(row, found?.Status ?? "Missing", found?.CaseId, found?.SlaDueAt ?? Due(row.Observation));
        }).ToArray();
        return new(securityId, items, rows.Count > take ? rows[take].Observation.ObservationId : null);
    }

    private static DateTimeOffset Due(SecurityFactorObservationRecord row) => row.RecordedAt.AddDays(RestatementSlaDays);

    private static string Key(SecurityFactorObservationRecord row)
        => FormattableString.Invariant($"factor-restatement:{row.SecurityId:D}:{row.EffectiveDate:yyyy-MM-dd}:{row.ObservationId:D}");

    private static SecurityMasterExceptionObservation Case(SecurityFactorTransition transition)
    {
        var row = transition.Observation;
        return new(Key(row), FactorRestatementCategory, "SM_FACTOR_RESTATED", row.SecurityId, "Error",
            FormattableString.Invariant($"Pool factor restated for {row.EffectiveDate:yyyy-MM-dd}"),
            FormattableString.Invariant($"{row.Source} reported {row.Factor} ({row.ObservationId:D}), previously {transition.PriorFactor} ({transition.PriorObservationId:D}). Review any recognised paydown for this date."),
            Due(row));
    }
}
