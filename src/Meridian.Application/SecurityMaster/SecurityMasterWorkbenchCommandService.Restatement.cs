using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Workstation;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

public sealed partial class SecurityMasterWorkbenchCommandService
{
    private sealed record Routing(long Version, string Json, SecurityMasterRestatementDecision Decision);

    private async Task<Routing?> FindPreparedRoutingAsync(PublishSecurityMasterRevisionRequest request, CancellationToken ct)
    {
        if (_changeOutbox is not ISecurityMasterRestatementRecovery recovery ||
            await recovery.FindPreparedAsync(request.SecurityId, request.RevisionId, ct).ConfigureAwait(false) is not { } saved)
            return null;

        var evidence = JsonSerializer.Deserialize(saved.DecisionJson, RestatementJsonContext.Default.RestatementEvidence);
        if (evidence?.Candidates is null || evidence.RevisionId != request.RevisionId ||
            !evidence.Candidates.Select(c => c.ReportId).Order().SequenceEqual(evidence.CandidateReportIds))
            throw new InvalidOperationException($"Invalid prepared decision for revision '{request.RevisionId:D}'.");
        return new Routing(saved.Version, evidence.ForDelivery(), new(evidence.RestatementRequired, evidence.Candidates)
        {
            GovernedFrom = evidence.GovernedFrom,
            GovernedUntil = evidence.GovernedUntil
        });
    }

    private async Task<Routing?> PrepareRoutingAsync(PublishSecurityMasterRevisionRequest request,
        SecurityMasterCanonicalMergeOutcomeDto? merge, SecurityMasterRestatementDecision decision, CancellationToken ct)
    {
        if (_changeOutbox is null || merge?.Outcome is SecurityMasterCanonicalMergeOutcomeKind.OverlayOnly
            or SecurityMasterCanonicalMergeOutcomeKind.NotApplicable)
            return null;

        // A later edit can already be at the stream head by the time the period locks
        // resolve. Only the actual append result identifies the event for a new merge.
        long? version;
        if (merge?.Outcome == SecurityMasterCanonicalMergeOutcomeKind.Merged)
        {
            version = merge.CanonicalVersion;
            if (version is not > 0)
                throw new InvalidOperationException($"Missing canonical version for merged revision '{request.RevisionId:D}'.");
        }
        else
        {
            // AlreadyCanonical can be either a true no-op or a retry after a committed
            // merge. The current value and version cannot establish which revision wrote it.
            var history = await _eventStore.LoadAsync(request.SecurityId, ct).ConfigureAwait(false);
            version = history.Where(e => e.SecurityId == request.SecurityId && SecurityMasterWriteAuthority.BelongsToRevision(e, request.RevisionId))
                .Select(e => (long?)e.StreamVersion).SingleOrDefault();
            if (version is null)
                return null;
        }

        var evidence = new RestatementEvidence(request.RevisionId, decision.RestatementRequired,
            decision.GovernedFrom, decision.GovernedUntil,
            decision.Candidates.Select(c => c.ReportId).Order().ToArray(), decision.Candidates);
        var json = JsonSerializer.Serialize(evidence, RestatementJsonContext.Default.RestatementEvidence);
        if (_changeOutbox is ISecurityMasterRestatementRecovery recovery &&
            !await recovery.PrepareAsync(request.SecurityId, version.Value, json, ct).ConfigureAwait(false))
            throw new InvalidOperationException(
                $"Cannot prepare routing for revision '{request.RevisionId:D}' on '{request.SecurityId:D}' version {version}.");
        return new Routing(version.Value, evidence.ForDelivery(), decision);
    }

    private async Task PersistRestatementDecisionAsync(PublishSecurityMasterRevisionRequest request, Routing? routing, CancellationToken ct)
    {
        if (routing is not null && !await _changeOutbox!.RecordRestatementDecisionAsync(
                request.SecurityId, routing.Version, routing.Json, ct).ConfigureAwait(false))
            throw new InvalidOperationException(
                $"Restatement routing for revision '{request.RevisionId:D}' could not be attached to '{request.SecurityId:D}' version {routing.Version}. Check the change record before retrying publication.");
    }
}

internal sealed record RestatementEvidence(Guid RevisionId, bool RestatementRequired,
    DateOnly? GovernedFrom, DateOnly? GovernedUntil, Guid[] CandidateReportIds, IReadOnlyList<RestatementCandidateDto>? Candidates)
{
    // Changed lines and evidence links are for recovery only. Consumers receive report IDs.
    internal string ForDelivery() => JsonSerializer.Serialize(this with { Candidates = null }, RestatementJsonContext.Default.RestatementEvidence);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RestatementEvidence))]
internal sealed partial class RestatementJsonContext : JsonSerializerContext;
