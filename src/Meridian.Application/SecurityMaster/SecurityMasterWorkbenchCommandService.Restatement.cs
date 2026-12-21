using System.Text.Json;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;

namespace Meridian.Application.SecurityMaster;

public sealed partial class SecurityMasterWorkbenchCommandService
{
    private async Task PersistRestatementDecisionAsync(PublishSecurityMasterRevisionRequest request,
        SecurityMasterCanonicalMergeOutcomeDto? merge, SecurityMasterRestatementDecision decision, CancellationToken ct)
    {
        if (_changeOutbox is null || merge?.Outcome is SecurityMasterCanonicalMergeOutcomeKind.OverlayOnly
            or SecurityMasterCanonicalMergeOutcomeKind.NotApplicable)
            return;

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
                return;
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("revisionId", request.RevisionId);
            writer.WriteBoolean("restatementRequired", decision.RestatementRequired);
            if (decision.GovernedFrom is { } governedFrom)
                writer.WriteString("governedFrom", governedFrom.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
            if (decision.GovernedUntil is { } governedUntil)
                writer.WriteString("governedUntil", governedUntil.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
            writer.WriteStartArray("candidateReportIds");
            foreach (var candidate in decision.Candidates.OrderBy(candidate => candidate.ReportId))
                writer.WriteStringValue(candidate.ReportId);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        if (!await _changeOutbox.RecordRestatementDecisionAsync(request.SecurityId, version.Value,
                System.Text.Encoding.UTF8.GetString(buffer.ToArray()), ct).ConfigureAwait(false))
            throw new InvalidOperationException(
                $"Restatement routing for revision '{request.RevisionId:D}' could not be attached to '{request.SecurityId:D}' version {version}. Check the change record before retrying publication.");
    }
}
