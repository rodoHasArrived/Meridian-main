namespace Meridian.Contracts.Workstation;

/// <summary>
/// The period an approved field correction would govern (ADR-034). A later terms change that does not
/// hold the approved value ends it: from <see cref="GovernsUntil"/> readers use that change's value.
/// </summary>
/// <param name="GovernsFrom">The correction's effective date, or now when it states none.</param>
/// <param name="GovernsUntil">When the value stops applying; null when nothing recorded ends it.</param>
/// <param name="EndedByVersion">The recorded version that ends it.</param>
/// <param name="ApprovedValue">The proposed value of the field, as stored JSON keyed by term.</param>
/// <param name="ValueAfterEnd">The field from <see cref="GovernsUntil"/> on, in the same form.</param>
/// <param name="OtherTermsRestated">
/// Other terms whose value on the effective date differs from the latest one. The correction is written
/// as a complete document, so the latest values apply to these from the effective date too.
/// </param>
public sealed record SecurityCorrectionWindowDto(
    Guid SecurityId,
    Guid RevisionId,
    string? FieldPath,
    DateTimeOffset GovernsFrom,
    DateTimeOffset? GovernsUntil,
    long? EndedByVersion,
    string? ApprovedValue,
    string? ValueAfterEnd,
    IReadOnlyList<string> OtherTermsRestated);
