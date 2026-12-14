using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Meridian.Contracts.FundStructure;

namespace Meridian.Contracts.Ledger;

/// <summary>
/// One run of consecutive days on which a legal agreement is active but no single approved accounting profile revision
/// pinned to the version in force applies (ADR-036). These are the days an accrual would refuse.
/// </summary>
/// <remarks>
/// <see cref="Reason"/> is <c>no-approved-profile</c>, <c>ambiguous-profile</c> or <c>repin-required</c>.
/// <see cref="Through"/> is inclusive.
/// </remarks>
public sealed record IntercompanyProfileCoverageGapDto(Guid ArrangementId, string ArrangementReference,
    IntercompanyAccountingTemplateKindDto TemplateKind, Guid AgreementId, int? LegalAgreementVersion,
    int? PinnedAgreementVersion, DateOnly From, DateOnly Through, string Reason);

/// <summary>Read-only profile coverage for one ledger book over <c>[From, Through]</c>. Never changes close or posting eligibility.</summary>
public sealed record IntercompanyProfileCoverageDto(Guid LedgerBookId, DateOnly From, DateOnly Through,
    IReadOnlyList<IntercompanyProfileCoverageGapDto> Gaps, IReadOnlyList<IntercompanyObligationSourceVersionDto> SourceVersions);

/// <summary>Reads accounting-profile coverage gaps for the obligation monitor and the amendment workflow.</summary>
public interface IIntercompanyProfileCoverageSource
{
    Task<IntercompanyProfileCoverageDto> GetAsync(IntercompanyAgreementCallContext context, Guid ledgerBookId,
        DateOnly from, DateOnly through, CancellationToken ct = default);
}

/// <summary>
/// Drafts, for every accounting profile pinned to an earlier version of the agreement, a successor revision pinned to the
/// exact approved <paramref name="AgreementVersion"/> and its payload hash. Drafts only; each still needs its own review.
/// </summary>
public sealed record DraftIntercompanyProfileRepinsRequest(Guid RequestId, int AgreementVersion, string Reason);

/// <summary><see cref="Outcome"/> is <c>Drafted</c>, <c>AlreadyPinned</c> or <c>Skipped</c>, with <see cref="Detail"/> saying why.</summary>
public sealed record IntercompanyProfileRepinOutcomeDto(Guid ArrangementId, string ArrangementReference,
    IntercompanyAccountingTemplateKindDto TemplateKind, string Outcome, string? Detail = null,
    Guid? RevisionId = null, long? Version = null, int? PreviousAgreementVersion = null);

public sealed record IntercompanyProfileRepinResultDto(Guid AgreementId, int AgreementVersion, string PayloadHash,
    DateOnly EffectiveFrom, DateOnly? EffectiveTo, IReadOnlyList<IntercompanyProfileRepinOutcomeDto> Profiles);

/// <summary>One changed field between two agreement drafts, keyed by its JSON path (for example <c>terms.fixedAnnualRate</c>).</summary>
public sealed record IntercompanyAgreementFieldChangeDto(string Field, string? Before, string? After);

/// <summary>Field-level changes of a proposal against the approved version it was based on.</summary>
public sealed record IntercompanyAgreementProposalChangesDto(Guid AgreementId, Guid ProposalId, int? BaseAgreementVersion,
    IReadOnlyList<IntercompanyAgreementFieldChangeDto> Changes);

/// <summary>Pure field-level comparison of two agreement drafts, shared by the server, browser seam and desktop.</summary>
public static class IntercompanyAgreementTermsComparer
{
    public static IReadOnlyList<IntercompanyAgreementFieldChangeDto> Compare(IntercompanyAgreementDraftDto? before, IntercompanyAgreementDraftDto after)
    {
        ArgumentNullException.ThrowIfNull(after);
        var left = Flatten(before);
        var right = Flatten(after);
        return left.Keys.Union(right.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(field => new IntercompanyAgreementFieldChangeDto(field, left.GetValueOrDefault(field), right.GetValueOrDefault(field)))
            .Where(change => !string.Equals(change.Before, change.After, StringComparison.Ordinal)).ToArray();
    }

    private static Dictionary<string, string?> Flatten(IntercompanyAgreementDraftDto? draft)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (draft is not null)
            Walk(JsonSerializer.SerializeToNode(draft, FundStructureContractsJsonContext.Default.IntercompanyAgreementDraftDto), "", values);
        return values;
    }

    private static void Walk(JsonNode? node, string path, Dictionary<string, string?> values)
    {
        switch (node)
        {
            case JsonObject item:
                foreach (var (key, child) in item)
                    Walk(child, path.Length == 0 ? key : $"{path}.{key}", values);
                break;
            case JsonArray list:
                for (var index = 0; index < list.Count; index++)
                    Walk(list[index], $"{path}[{index}]", values);
                break;
            case JsonValue value:
                values[path] = value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString();
                break;
        }
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<IntercompanyObligationHorizonStatusDto>))]
public enum IntercompanyObligationHorizonStatusDto { Proposed, Active, Rejected, Superseded }

[JsonConverter(typeof(JsonStringEnumConverter<IntercompanyObligationHorizonActionDto>))]
public enum IntercompanyObligationHorizonActionDto { Propose, Approve, Reject, Supersede }

public sealed record IntercompanyObligationHorizonEventDto(Guid EventId, Guid RequestId, IntercompanyObligationHorizonActionDto Action,
    string Actor, DateTimeOffset RecordedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null);

/// <summary>
/// A reviewed per-tenant default for the obligation monitor's agreement expiry horizon (ADR-036). Monitor and work-queue
/// reads use it when the caller names no horizon; a request that names one still wins. Without an active setting the
/// default stays <see cref="IntercompanyObligationHorizonDefaults.Days"/>.
/// </summary>
public sealed record IntercompanyObligationHorizonSettingDto(Guid SettingId, string TenantId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CompanyId,
    int ExpiryHorizonDays, long Version, IntercompanyObligationHorizonStatusDto Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateOnly? ActiveFrom,
    IReadOnlyList<IntercompanyObligationHorizonEventDto> Events);

/// <summary>The effective default a client should show; <see cref="SettingId"/> is null when no reviewed setting is active.</summary>
public sealed record IntercompanyObligationHorizonDto(int ExpiryHorizonDays, Guid? SettingId, long? Version,
    IReadOnlyList<IntercompanyObligationHorizonSettingDto> Settings);

public sealed record ProposeIntercompanyObligationHorizonRequest(Guid RequestId, int ExpiryHorizonDays, string Reason);

/// <summary>Approves or rejects exactly the proposed version the reviewer saw.</summary>
public sealed record DecideIntercompanyObligationHorizonRequest(Guid RequestId, IntercompanyObligationHorizonActionDto Action,
    long ExpectedVersion, string? Reason = null);

public static class IntercompanyObligationHorizonDefaults
{
    public const int Days = 30;
    public const int MaximumDays = 3660;
}

/// <summary>Append-only, tenant-scoped horizon setting versions.</summary>
public interface IIntercompanyObligationHorizonStore
{
    Task<IntercompanyObligationHorizonSettingDto?> GetAsync(string tenantId, Guid settingId, CancellationToken ct = default);
    Task<IReadOnlyList<IntercompanyObligationHorizonSettingDto>> ListAsync(string tenantId, CancellationToken ct = default);
    Task<IntercompanyObligationHorizonSettingDto> AppendAsync(IntercompanyObligationHorizonSettingDto next, long expectedVersion, CancellationToken ct = default);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(IntercompanyProfileCoverageDto))]
[JsonSerializable(typeof(DraftIntercompanyProfileRepinsRequest))]
[JsonSerializable(typeof(IntercompanyProfileRepinResultDto))]
[JsonSerializable(typeof(IntercompanyAgreementProposalChangesDto))]
[JsonSerializable(typeof(IntercompanyObligationHorizonSettingDto))]
[JsonSerializable(typeof(IntercompanyObligationHorizonSettingDto[]))]
[JsonSerializable(typeof(IntercompanyObligationHorizonDto))]
[JsonSerializable(typeof(ProposeIntercompanyObligationHorizonRequest))]
[JsonSerializable(typeof(DecideIntercompanyObligationHorizonRequest))]
public sealed partial class IntercompanyAmendmentJsonContext : JsonSerializerContext;
