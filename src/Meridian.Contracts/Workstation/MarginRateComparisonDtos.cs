namespace Meridian.Contracts.Workstation;

/// <summary>One signed USD charge from retained statement evidence for a single linked account.</summary>
public sealed record MarginInterestChargeDto(
    string Version, string? EventId, string SignedAmount, DateTimeOffset ChargedAtUtc,
    DateTimeOffset RetainedAtUtc, string EvidencePath);

public sealed record MarginChargeSelectionDto(
    Guid FundAccountId, Guid LinkId, DateOnly ChargedOn, IReadOnlyList<MarginInterestChargeDto> Charges);

/// <summary>The operator confirms the inclusive period for a specific statement charge. No amount comes from the client.</summary>
public sealed record MarginRateComparisonRequest(
    Guid FundAccountId, Guid LinkId, DateOnly ChargedOn, string ChargeVersion,
    DateOnly FirstDay, DateOnly LastDay, bool ConfirmPeriodAndAct360, bool ConfirmLiveStatementAccount);

public sealed record SofrIndexLevelDto(DateOnly Date, string Level, DateTimeOffset ReadAt, string SourceNote);

/// <summary>Observed charge over reported USD loan-days and the compounded SOFR Index over the same interval.</summary>
public sealed record MarginRateComparisonDto(
    Guid FundAccountId, Guid LinkId, MarginInterestChargeDto Charge, DateOnly FirstDay, DateOnly LastDay,
    IReadOnlyList<MarginLoanDayDto> DailyReports, string LoanDaysUsd, string AnnualizedChargePercent,
    SofrIndexLevelDto Opening, SofrIndexLevelDto Closing, string CompoundedSofrPercent,
    string DifferenceBasisPoints, IReadOnlyList<string> Notes);
