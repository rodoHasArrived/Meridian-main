using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Ledger;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Routes direct corrections through the same period locks as governed publications. Only the
/// decision and a deployment-wide review prompt leave this service. No books, customer identities,
/// amounts or report links are exposed in the shared exception queue.
/// </summary>
public sealed class SecurityMasterChangeDispatcher(
    ISecurityMasterChangeDelivery outbox,
    ISecurityMasterEventStore events,
    ILedgerJournalStore ledger,
    IPeriodAwareRestatementResolver periods,
    ISecurityMasterExceptionCaseStore cases,
    ILogger<SecurityMasterChangeDispatcher> logger)
{
    public const string Category = "TermRestatement";
    private const int BatchSize = 50;
    private static readonly TimeSpan ClaimTimeout = TimeSpan.FromMinutes(5);

    public async Task<int> DispatchAsync(CancellationToken ct = default)
    {
        // A different owner for every lease prevents a late ack by a previous invocation.
        var consumer = $"security-restatement-{Guid.NewGuid():N}";
        var batch = await outbox.ClaimAsync(consumer, BatchSize, ClaimTimeout, ct).ConfigureAwait(false);
        var delivered = 0;
        foreach (var change in batch)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var json = change.RestatementDecisionJson;
                if (json is null)
                {
                    var decision = await DecideAsync(change, ct).ConfigureAwait(false);
                    json = JsonSerializer.Serialize(decision, DirectRoutingJsonContext.Default.DirectRouting);
                    if (!await outbox.SaveClaimedDecisionAsync(consumer, change.ChangeId, json, ct).ConfigureAwait(false))
                        continue;
                }

                // A crash after either write is safe. Never recompute a retained decision using
                // later period locks, and never refresh a previous (possibly closed) review case.
                using var document = JsonDocument.Parse(json);
                var evidence = document.RootElement;
                if (evidence.GetProperty("restatementRequired").GetBoolean())
                {
                    var observation = new SecurityMasterExceptionObservation(
                        $"term-restatement:{change.SecurityId:D}:{change.ChangeId:D}", Category,
                        "SM_RESTATEMENT_REQUIRED", change.SecurityId, "Error",
                        $"Review closed-period impact of security version {change.StreamVersion}",
                        "A security change may affect a closed accounting period. Review the dated terms and affected reports before proposing a restatement.",
                        change.RecordedAt.AddDays(1));
                    await cases.EnsureOnceAsync(change.ChangeId, observation, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
                }

                delivered += await outbox.MarkProcessedAsync(consumer, [change.ChangeId], ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Leave this one leased until expiry. One unavailable dependency or damaged
                // event must not starve other changes or produce a false acknowledgement.
                logger.LogError(ex, "Security change {ChangeId} deferred until its delivery lease expires", change.ChangeId);
            }
        }

        return delivered;
    }

    private async Task<DirectRouting> DecideAsync(SecurityMasterChangeRecord change, CancellationToken ct)
    {
        // An initial creation supersedes no prior terms. Evaluate corrections against the
        // exact committed event, even if several later revisions have arrived since.
        if (change.StreamVersion == 1 && change.EventType == "SecurityCreated")
            return new(change.ChangeId, false, null, null);

        var history = await events.LoadAsync(change.SecurityId, ct).ConfigureAwait(false);
        var item = history.Single(e => e.StreamVersion == change.StreamVersion);
        if (item.SecurityId != change.SecurityId || item.EventType != change.EventType
            || SecurityMasterEventPayloads.ApprovedRevisionId(item.Metadata).HasValue)
            throw new InvalidOperationException("Direct correction does not match its retained event.");

        var current = SecurityMasterMapping.FromEventEnvelope(item);
        var effective = SecurityMasterValidTimeQuery.ReadValidFrom(item.Metadata) ?? current.EffectiveFrom;
        var previous = change.StreamVersion > 1
            ? SecurityMasterMapping.FromEventEnvelope(history.Single(e => e.StreamVersion == change.StreamVersion - 1))
            : null;
        if (SecurityTermsValidTime.Classify(previous, current) == SecurityTermsEventKind.IdentityOnly)
            return new(change.ChangeId, false, DateOnly.FromDateTime(effective.UtcDateTime), null);

        // A failure to discover the books must propagate. It is not an empty holdings set.
        var books = await ledger.ListLedgerBookIdsHoldingSecurityAsync(change.SecurityId, ct).ConfigureAwait(false);
        var impact = new SecurityMasterDownstreamImpactDto(null, false, SecurityMasterImpactSeverity.None,
            "Unscoped direct correction", "", "", "", "", 0, 0, books.Count, 0, 0, []);
        var published = new SecurityMasterRevisionPublishedEvent(change.SecurityId, change.ChangeId,
            change.StreamVersion, effective, [], impact, books, item.Actor, item.CorrelationId?.ToString("D"));
        var routing = await periods.ResolveAsync(published, ct).ConfigureAwait(false);
        return new(change.ChangeId, routing.RestatementRequired, routing.GovernedFrom, routing.GovernedUntil);
    }
}

internal sealed record DirectRouting(Guid ChangeId, bool RestatementRequired, DateOnly? GovernedFrom, DateOnly? GovernedUntil);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DirectRouting))]
internal sealed partial class DirectRoutingJsonContext : JsonSerializerContext;
