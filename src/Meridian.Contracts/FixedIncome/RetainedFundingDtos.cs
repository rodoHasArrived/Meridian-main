namespace Meridian.Contracts.FixedIncome;

/// <summary>One end-of-day observation. The balance is before any external funding, relative to the reserve.</summary>
public sealed record AlmFundingObservationDto(DateOnly Date, decimal ReserveRelativeBalance, decimal Increment, decimal RequiredToDate);

/// <summary>Effect of omitting just this receipt, with every other movement unchanged. Effects are not additive.</summary>
public sealed record AlmReceiptDependenceDto(Guid SecurityId, DateOnly PaymentDate, decimal Amount, bool IsForecast,
    decimal RequiredWithoutReceipt, decimal AdditionalRequirement);

/// <summary>Conditional minimum retained cash on a complete, single-currency contractual ladder.</summary>
public sealed record AlmRetainedFundingDto(string Currency, decimal MinimumReserve, decimal RequiredFunding,
    IReadOnlyList<AlmFundingObservationDto> Observations, IReadOnlyList<AlmReceiptDependenceDto> Receipts)
{
    public string Assumptions => "End-of-day netting. Added funds are retained through the horizon without repayment, interest, financing costs or FX. Requirements round up to currency precision. No borrowing or transfer is assumed to have occurred.";
}
