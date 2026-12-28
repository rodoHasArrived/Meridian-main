using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Core.ReferenceData;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// One retained line: the loan a broker reported in one account report, and the figures needed to judge
/// it. A null amount means the broker did not report it.
/// </summary>
internal sealed record MarginLoanObservation(
    Guid FundAccountId,
    string ProviderId,
    string ExternalAccountId,
    string? ConnectionId,
    string? Environment,
    Guid? LinkId,
    DateTimeOffset ReportedAt,
    DateTimeOffset SyncedAt,
    [property: JsonRequired] string? Currency,
    [property: JsonRequired] decimal? Loan,
    decimal? Cash,
    decimal? SettledCash,
    [property: JsonRequired] decimal? ShortMarketValue,
    bool IsComplete,
    string RawSnapshotFile);

/// <summary>What was read for one account. <paramref name="Observations"/> may be in any order and may repeat a report.</summary>
internal sealed record MarginLoanHistorySource(
    BrokerReportedAccountStateDto Account,
    IReadOnlyList<MarginLoanObservation> Observations,
    bool EarlierRecordsExist,
    bool Readable,
    int UnreadableLineCount);

/// <summary>
/// Turns recorded loan reports into days. It never fills a missing day, averages, or adds accounts
/// together, and it gives no borrowing rate.
/// </summary>
internal static class MarginLoanHistory
{
    public const string RateUnavailableReason =
        "No borrowing rate is shown. A charge needs confirmed dates and a loan report for each day. Open the days of a live account to compare one USD debit with SOFR.";

    public static MarginLoanHistoryDto Build(
        IReadOnlyList<MarginLoanHistorySource> sources, DateOnly from, DateOnly to, DateTimeOffset generatedAt)
        => new(generatedAt, from, to,
            sources.Select(source => BuildAccount(source, from, to, UtcDate(generatedAt))).ToArray(),
            RateUnavailableReason,
            [
                "Each figure is the last report received that day, not a closing balance. Days are UTC dates.",
                "A balance is recorded only when an account sync reads the broker. Days without a sync stay empty.",
                "Loans are worked out from net cash, so cash held in another currency or cash from short sales can hide part of a loan.",
                "Accounts are not added together, because one broker account can be linked to more than one fund account."
            ]);

    private static MarginLoanAccountHistoryDto BuildAccount(MarginLoanHistorySource source, DateOnly from, DateOnly to, DateOnly today)
    {
        var days = source.Observations
            .Where(line => UtcDate(line.ReportedAt) >= from && UtcDate(line.ReportedAt) <= to)
            // File order is not trusted, and a report recorded twice is one report.
            .GroupBy(static line => line.ReportedAt.UtcTicks)
            .Select(static report => report.MaxBy(static line => line.SyncedAt)!)
            .GroupBy(static line => UtcDate(line.ReportedAt))
            .OrderBy(static day => day.Key)
            .Select(static day => BuildDay(day.Key, day.OrderBy(static line => line.ReportedAt).ToArray()))
            .ToArray();

        var (inWindow, longestGap) = Coverage(days, source.EarlierRecordsExist ? from : null, to < today ? to : today);
        return new MarginLoanAccountHistoryDto(
            source.Account.FundAccountId, source.Account.ProviderId, source.Account.ExternalAccountId,
            BrokerAccountStateChanges.EnvironmentLabel(source.Account.Environment),
            days.Length == 0 ? null : days[0].Date, days.Length == 0 ? null : days[^1].Date,
            DaysRecorded: days.Length, DaysWithLoanFigure: days.Count(static day => day.Loan is not null),
            DaysInWindow: inWindow, LongestGapDays: longestGap, source.EarlierRecordsExist,
            source.Readable, source.UnreadableLineCount, days, source.Account.LinkId);
    }

    // The last report stands for the day even when it has no loan figure: an earlier figure may no longer hold.
    private static MarginLoanDayDto BuildDay(DateOnly date, IReadOnlyList<MarginLoanObservation> reports)
    {
        var last = reports[^1];
        var currency = Currency(last);
        var loan = currency is null ? null : last.Loan;
        var notes = new List<string>();
        if (loan is null)
        {
            notes.Add(currency is null
                ? "The report did not state a currency, so no loan figure is shown."
                : "The report did not show whether there was a loan.");
        }
        else if (last.ShortMarketValue is null)
        {
            notes.Add("The report gave no short market value. Cash from any short sales can hide part of a loan.");
        }
        else if (last.ShortMarketValue != 0m)
        {
            notes.Add("The account had short positions. Cash from short sales can hide part of a loan.");
        }

        if (reports.Any(report => Currency(report) is { } other && currency is not null && other != currency))
            notes.Add("An earlier report that day used another currency.");
        if (!last.IsComplete)
            notes.Add("The broker did not certify this report as complete.");
        return new MarginLoanDayDto(date, loan, currency, last.ReportedAt, reports.Count, last.IsComplete, notes,
            CompleteUsdLoanBasis: last.IsComplete && loan >= 0m && last.ShortMarketValue == 0m &&
                reports.All(static report => Currency(report) == "USD"));
    }

    private static (int DaysInWindow, int LongestGap) Coverage(MarginLoanDayDto[] days, DateOnly? knownStart, DateOnly end)
    {
        if ((knownStart ?? days.FirstOrDefault()?.Date) is not { } start)
            return (0, 0);

        // A report may be dated a few minutes past the reader's midnight.
        if (days.Length > 0 && days[^1].Date > end)
            end = days[^1].Date;
        if (end < start)
            return (0, 0);

        var longest = 0;
        var previous = start.DayNumber - 1;
        foreach (var day in days)
        {
            longest = Math.Max(longest, day.Date.DayNumber - previous - 1);
            previous = day.Date.DayNumber;
        }

        return (end.DayNumber - start.DayNumber + 1, Math.Max(longest, end.DayNumber - previous));
    }

    private static string? Currency(MarginLoanObservation line)
        => ProviderCurrencyCodes.TryNormalizeMajorUnit(line.Currency, out var code, out _) &&
            CurrencyCodeCatalog.IsRecognized(code) ? code : null;

    internal static DateOnly UtcDate(DateTimeOffset value) => DateOnly.FromDateTime(value.UtcDateTime);
}
