using Meridian.Contracts.FundStructure;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Application.FundStructure;

internal static class FundStructureCommandRules
{
    internal static FundStructureNodeKindDto ResolveKnownNodeKind(
        Guid nodeId,
        IReadOnlyDictionary<Guid, FundStructureNodeKindDto> nodeKinds)
    {
        if (nodeKinds.TryGetValue(nodeId, out var kind))
            return kind;

        throw new InvalidOperationException($"Node {nodeId} was not found.");
    }

    internal static InvestmentPortfolioSummaryDto ApplyOperatingParent(
        InvestmentPortfolioSummaryDto portfolio,
        Guid? clientId = null,
        Guid? fundId = null,
        Guid? sleeveId = null,
        Guid? vehicleId = null)
    {
        var populated = new[] { clientId.HasValue, fundId.HasValue, sleeveId.HasValue, vehicleId.HasValue }
            .Count(static hasValue => hasValue);
        if (populated > 1)
            throw new InvalidOperationException("A portfolio cannot be linked to more than one operating parent.");

        if (clientId.HasValue)
            return portfolio with { ClientId = clientId, FundId = null, SleeveId = null, VehicleId = null };
        if (fundId.HasValue)
            return portfolio with { ClientId = null, FundId = fundId, SleeveId = null, VehicleId = null };
        if (sleeveId.HasValue)
            return portfolio with { ClientId = null, FundId = null, SleeveId = sleeveId, VehicleId = null };
        if (vehicleId.HasValue)
            return portfolio with { ClientId = null, FundId = null, SleeveId = null, VehicleId = vehicleId };
        return portfolio;
    }

    internal static LegalEntitySummaryDto NormalizeLegalEntity(LegalEntitySummaryDto entity) =>
        entity with
        {
            Code = CleanRequired(entity.Code, entity.Code),
            Name = CleanRequired(entity.Name, entity.Name),
            Jurisdiction = CleanRequired(entity.Jurisdiction, entity.Jurisdiction),
            BaseCurrency = CleanRequired(entity.BaseCurrency, entity.BaseCurrency).ToUpperInvariant(),
            RegistrationNumber = NormalizeOptional(entity.RegistrationNumber),
            Description = NormalizeOptional(entity.Description),
            BeneficialOwners = NormalizeBeneficialOwners(entity.BeneficialOwners),
            LifecycleEvents = NormalizeLifecycleEvents(entity.LifecycleEvents)
        };

    internal static LegalEntitySummaryDto UpdateLegalEntity(
        LegalEntitySummaryDto existing,
        UpdateLegalEntityProfileRequest request) =>
        NormalizeLegalEntity(existing with
        {
            EntityType = request.EntityType ?? existing.EntityType,
            LegalForm = request.LegalForm ?? existing.LegalForm,
            Code = CleanRequired(request.Code, existing.Code),
            Name = CleanRequired(request.Name, existing.Name),
            Jurisdiction = CleanRequired(request.Jurisdiction, existing.Jurisdiction),
            BaseCurrency = CleanRequired(request.BaseCurrency, existing.BaseCurrency).ToUpperInvariant(),
            IsActive = request.IsActive ?? existing.IsActive,
            EffectiveFrom = request.EffectiveFrom ?? existing.EffectiveFrom,
            EffectiveTo = request.EffectiveTo ?? existing.EffectiveTo,
            Description = NormalizeOptional(request.Description) ?? existing.Description,
            RegistrationNumber = NormalizeOptional(request.RegistrationNumber) ?? existing.RegistrationNumber,
            LifecycleStatus = request.LifecycleStatus ?? existing.LifecycleStatus,
            BeneficialOwners = request.BeneficialOwners is null
                ? existing.BeneficialOwners
                : NormalizeBeneficialOwners(request.BeneficialOwners),
            LifecycleEvents = AppendLifecycleEvent(existing.LifecycleEvents, request.LifecycleEvent)
        });

    internal static IReadOnlyList<BeneficialOwnerSummaryDto> NormalizeBeneficialOwners(
        IReadOnlyList<BeneficialOwnerSummaryDto>? owners) =>
        owners is null
            ? []
            : owners
                .Where(static owner => !string.IsNullOrWhiteSpace(owner.OwnerName))
                .Select(static owner => owner with
                {
                    OwnerName = owner.OwnerName.Trim(),
                    OwnerIdentifier = NormalizeOptional(owner.OwnerIdentifier),
                    Notes = NormalizeOptional(owner.Notes)
                })
                .ToList();

    internal static IReadOnlyList<LegalEntityLifecycleEventDto> NormalizeLifecycleEvents(
        IReadOnlyList<LegalEntityLifecycleEventDto>? events) =>
        events is null
            ? []
            : events
                .Where(static lifecycleEvent => !string.IsNullOrWhiteSpace(lifecycleEvent.RecordedBy)
                    && !string.IsNullOrWhiteSpace(lifecycleEvent.Summary))
                .Select(static lifecycleEvent => lifecycleEvent with
                {
                    RecordedBy = lifecycleEvent.RecordedBy.Trim(),
                    Summary = lifecycleEvent.Summary.Trim(),
                    EvidenceReference = NormalizeOptional(lifecycleEvent.EvidenceReference)
                })
                .OrderBy(static lifecycleEvent => lifecycleEvent.OccurredAt)
                .ThenBy(static lifecycleEvent => lifecycleEvent.EventId)
                .ToList();

    internal static IReadOnlyList<LegalEntityLifecycleEventDto> AppendLifecycleEvent(
        IReadOnlyList<LegalEntityLifecycleEventDto>? current,
        LegalEntityLifecycleEventDto? lifecycleEvent)
    {
        var events = NormalizeLifecycleEvents(current).ToList();
        if (lifecycleEvent is not null)
            events.AddRange(NormalizeLifecycleEvents([lifecycleEvent]));

        return events
            .GroupBy(static item => item.EventId)
            .Select(static group => group.Last())
            .OrderBy(static item => item.OccurredAt)
            .ThenBy(static item => item.EventId)
            .ToList();
    }

    internal static string CleanRequired(string? candidate, string fallback)
    {
        var value = string.IsNullOrWhiteSpace(candidate) ? fallback : candidate;
        return value.Trim();
    }
}
