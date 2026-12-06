namespace Meridian.Contracts.Workstation;

/// <summary>
/// Provider-reported financing charges and credits across external accounts, read from retained
/// statement evidence. Every amount is a signed sum of what the provider reported, in the currency
/// the provider reported it in; a negative amount is cash leaving the account. Nothing here is a
/// ledger balance, an accrual Meridian computed, or an interest rate Meridian inferred.
/// </summary>
public sealed record FinancingCostCenterDto(
    DateTimeOffset GeneratedAtUtc = default,
    DateOnly? FromDate = null,
    DateOnly? ToDate = null,
    IReadOnlyList<FinancingCostAccountDto> Accounts = default!,
    IReadOnlyList<FinancingCostCurrencyTotalDto> CurrencyTotals = default!,
    int AccountCount = default,
    int EvidenceFileCount = default,
    int DuplicateEventsSuppressed = default,
    int UnattributedEventCount = default,
    string AuthorityNote = default!,
    string NextAction = default!);

/// <summary>
/// One external account at one provider. <see cref="Currencies"/> holds one row per currency the
/// provider reported a financing event in; amounts in different currencies are never added.
/// </summary>
public sealed record FinancingCostAccountDto(
    string ProviderId = default!,
    string AccountId = default!,
    string? FundAccountId = null,
    DateTimeOffset? PrincipalAsOf = null,
    string? PrincipalCurrency = null,
    decimal? ReportedMarginLoan = null,
    bool? ActivityComplete = null,
    IReadOnlyList<FinancingCostCurrencyDto> Currencies = default!,
    IReadOnlyList<FinancingBorrowPositionDto> BorrowPositions = default!,
    IReadOnlyList<string> EvidencePaths = default!,
    IReadOnlyList<string> Notes = default!);

/// <summary>
/// Financing events for one account in one currency. An amount is <c>null</c> when no event of
/// that kind was reported, which is different from events that sum to zero.
/// <para>
/// <see cref="ChargedNet"/> sums only events the provider reported as charged or paid. Events the
/// provider reported as accruals sit in <see cref="AccruedNotCharged"/>, and events whose basis the
/// retained evidence does not state sit in <see cref="UnclassifiedBasis"/>; neither is added to the
/// charged figures, because an accrual and the later charge for the same interest would count it
/// twice.
/// </para>
/// </summary>
public sealed record FinancingCostCurrencyDto(
    string? Currency = null,
    decimal? MarginInterest = null,
    decimal? BorrowFees = null,
    decimal? CreditInterest = null,
    decimal? BorrowRebates = null,
    decimal? ChargedNet = null,
    int ChargedEventCount = default,
    decimal? AccruedNotCharged = null,
    int AccruedEventCount = default,
    decimal? UnclassifiedBasis = null,
    int UnclassifiedEventCount = default,
    DateOnly? FirstEventDate = null,
    DateOnly? LastEventDate = null);

/// <summary>
/// A provider-reported borrow position from the account's most recent retained statement. The rate
/// and daily cost are the provider's own figures and are <c>null</c> when it did not report them.
/// </summary>
public sealed record FinancingBorrowPositionDto(
    string Symbol = default!,
    decimal Quantity = default,
    string Status = default!,
    string? Currency = null,
    decimal? BorrowRate = null,
    decimal? DailyCost = null,
    decimal? Collateral = null,
    DateOnly? RecallDate = null);

/// <summary>
/// Charged financing events in one currency across every visible account. Accounts are counted
/// when they reported at least one charged event in that currency.
/// </summary>
public sealed record FinancingCostCurrencyTotalDto(
    string? Currency = null,
    int AccountCount = default,
    decimal? MarginInterest = null,
    decimal? BorrowFees = null,
    decimal? CreditInterest = null,
    decimal? BorrowRebates = null,
    decimal? ChargedNet = null);
