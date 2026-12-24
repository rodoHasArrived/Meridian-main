using Meridian.Contracts.EntityMaster;
using Meridian.Contracts.SecurityMaster;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Application.EntityMaster;

/// <summary>
/// ADR-033 stage 1 (counterparty identity): records an OTC master agreement's counterparty as an
/// entity-master entity on create or amend. The link follows the LEI only: the entity with that LEI is
/// found, or registered under the agreement's counterparty name, and its id is recorded. A request with no
/// LEI, or an LEI the entity master cannot accept, carries no link. The counterparty name never selects an
/// entity. Links fill in on each agreement's next write; there is no bulk backfill.
/// </summary>
public sealed class OtcCounterpartyEntityLinker
{
    private readonly IEntityMasterStore _entityMaster;
    private readonly ILogger<OtcCounterpartyEntityLinker> _logger;

    public OtcCounterpartyEntityLinker(IEntityMasterStore entityMaster, ILogger<OtcCounterpartyEntityLinker>? logger = null)
    {
        _entityMaster = entityMaster ?? throw new ArgumentNullException(nameof(entityMaster));
        _logger = logger ?? NullLogger<OtcCounterpartyEntityLinker>.Instance;
    }

    /// <summary>
    /// Returns <paramref name="request"/> with <see cref="UpsertOtcMasterAgreementRequest.CounterpartyEntityId"/>
    /// set from its LEI, replacing any id the caller supplied.
    /// </summary>
    public async Task<UpsertOtcMasterAgreementRequest> LinkAsync(UpsertOtcMasterAgreementRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        // The store applies the same rules; applying them first keeps a refused agreement from registering an entity.
        request = OtcContractRules.Normalize(request with { CounterpartyEntityId = null });

        string? lei;
        try
        {
            lei = EntityMasterRules.NormalizeLei(request.CounterpartyLei);
        }
        catch (ArgumentException)
        {
            // The OTC rules accept any 20-character LEI; the entity master requires ISO 17442 form. An
            // identifier the master cannot hold records no link rather than refusing the agreement.
            _logger.LogWarning(
                "OTC master agreement {AgreementId} carries a counterparty LEI the entity master cannot accept; no counterparty entity link is recorded.",
                request.AgreementId);
            return request with { CounterpartyEntityId = null };
        }

        if (lei is null)
            return request with { CounterpartyEntityId = null };

        var entity = await _entityMaster.FindByLeiAsync(lei, ct).ConfigureAwait(false);
        if (entity is null)
        {
            try
            {
                entity = await _entityMaster.CreateEntityAsync(new CreateLegalEntityRequest(request.Counterparty, lei, null, null), actor.Trim(), ct).ConfigureAwait(false);
                _logger.LogInformation(
                    "Registered entity-master entity {EntityId} for OTC counterparty LEI {Lei}.",
                    entity.EntityId,
                    lei);
            }
            catch (InvalidOperationException)
            {
                // Another writer registered the same LEI between the lookup and the insert.
                entity = await _entityMaster.FindByLeiAsync(lei, ct).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"The entity master refused LEI '{lei}' but holds no entity with it.");
            }
        }

        return request with { CounterpartyEntityId = entity.EntityId };
    }
}
