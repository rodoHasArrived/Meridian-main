using System.Text.Json.Serialization;

namespace Meridian.Contracts.Workstation;

/// <summary>
/// The last account report a broker gave on one UTC day. It is not a closing balance. A day without a
/// report has no row; no figure is carried into it.
/// </summary>
/// <param name="Loan">
/// The loan in that report, as an exact decimal string. Null when the report gave no loan figure or no
/// currency. Zero only when the broker's figures showed zero.
/// </param>
/// <param name="ReportCount">How many different reports were recorded that day.</param>
/// <param name="IsComplete">Whether the broker certified the report as complete.</param>
/// <param name="Notes">What limits this day's figure, for example short sales that can hide part of a loan.</param>
/// <param name="CompleteUsdLoanBasis">Whether the day has a complete USD report with known zero short exposure.</param>
public sealed record MarginLoanDayDto(
    DateOnly Date,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
    decimal? Loan,
    string? Currency,
    DateTimeOffset ReportedAt,
    int ReportCount,
    bool IsComplete,
    IReadOnlyList<string> Notes,
    bool CompleteUsdLoanBasis = false);

/// <summary>
/// The recorded loan reports of one linked broker account. Only its current link is read.
/// </summary>
/// <param name="FirstRecordedDate">First day with a report inside the requested dates.</param>
/// <param name="DaysRecorded">Days with a report. Some of them may have no loan figure.</param>
/// <param name="DaysInWindow">
/// Calendar days from the first recorded day, or from the start of the requested dates when an earlier
/// record exists, to the end of the requested dates or today, whichever is earlier.
/// </param>
/// <param name="LongestGapDays">The most days in a row without a report, over the same days.</param>
/// <param name="EarlierRecordsExist">Whether anything was recorded before the requested dates.</param>
/// <param name="HistoryReadable">
/// False when any part of the record could not be read. The days without a row are then unknown.
/// </param>
/// <param name="UnreadableLineCount">Records that could not be used. Zero when a whole file could not be opened.</param>
/// <param name="LinkId">The exact current brokerage link, if recorded.</param>
public sealed record MarginLoanAccountHistoryDto(
    Guid FundAccountId,
    string ProviderId,
    string ExternalAccountId,
    string Environment,
    DateOnly? FirstRecordedDate,
    DateOnly? LastRecordedDate,
    int DaysRecorded,
    int DaysWithLoanFigure,
    int DaysInWindow,
    int LongestGapDays,
    bool EarlierRecordsExist,
    bool HistoryReadable,
    int UnreadableLineCount,
    IReadOnlyList<MarginLoanDayDto> Days,
    Guid? LinkId = null);

/// <summary>
/// Loan balances brokers reported, as each account sync recorded them. It gives no borrowing rate, no
/// average and no total: the broker's charge does not say which days it covers, days can be missing,
/// and one broker account can be linked to more than one fund account.
/// </summary>
public sealed record MarginLoanHistoryDto(
    DateTimeOffset GeneratedAt,
    DateOnly From,
    DateOnly To,
    IReadOnlyList<MarginLoanAccountHistoryDto> Accounts,
    string RateUnavailableReason,
    IReadOnlyList<string> Notes);
