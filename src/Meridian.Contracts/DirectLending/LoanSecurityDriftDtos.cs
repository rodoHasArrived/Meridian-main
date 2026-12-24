namespace Meridian.Contracts.DirectLending;

/// <summary>Loans whose terms disagree with the Security Master security they are linked to.</summary>
/// <param name="LoansNotCompared">Loans with no usable link or no readable security. They are not counted as agreeing.</param>
/// <param name="Truncated">True when the book holds more open loans than one report compares.</param>
public sealed record LoanSecurityDriftReportDto(
    DateTimeOffset GeneratedAtUtc,
    int LoansCompared,
    int LoansWithDifferences,
    int LoansNotCompared,
    bool Truncated,
    IReadOnlyList<LoanSecurityDriftDto> Loans);

/// <summary>One loan that differs from its security, or could not be compared. Agreeing loans are only counted.</summary>
/// <param name="Status">"Differs" or "NotCompared".</param>
/// <param name="Reason">Why the loan was not compared; null when it was.</param>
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
