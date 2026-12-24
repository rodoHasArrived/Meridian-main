namespace Meridian.Contracts.DirectLending;

/// <summary>Loans whose terms disagree with the Security Master security they are linked to.</summary>
/// <param name="LoansCompared">Loans compared on every field, or found to differ on at least one.</param>
/// <param name="LoansNotCompared">
/// Loans with no usable link, no readable security, or a security that does not state every compared
/// field. They are not counted as agreeing.
/// </param>
/// <param name="Truncated">True when the book holds more open loans than one report compares.</param>
public sealed record LoanSecurityDriftReportDto(
    DateTimeOffset GeneratedAtUtc,
    int LoansCompared,
    int LoansWithDifferences,
    int LoansNotCompared,
    bool Truncated,
    IReadOnlyList<LoanSecurityDriftDto> Loans);

/// <summary>One loan that differs from its security, or could not be compared. Agreeing loans are only counted.</summary>
/// <param name="Status">"Differs"; "PartlyCompared" when no difference was found but some field could not be compared; or "NotCompared".</param>
/// <param name="Reason">What was not compared and why, also beside differences; null when every field was compared.</param>
public sealed record LoanSecurityDriftDto(
    Guid LoanId,
    string FacilityName,
    string LoanStatus,
    Guid? SecurityId,
    string? SecurityName,
    long? SecurityVersion,
    string Status,
    string? Reason,
    IReadOnlyList<LoanSecurityDifferenceDto> Differences);

/// <summary>One field on which the loan and its security disagree.</summary>
/// <param name="Field">"currency", "maturity", "assetClass" or "spreadBps".</param>
/// <param name="BlocksPosting">True when loan journals are refused until the difference is resolved.</param>
public sealed record LoanSecurityDifferenceDto(
    string Field,
    string? LoanValue,
    string? SecurityValue,
    bool BlocksPosting);
