using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Meridian.Contracts.Api;
using Meridian.Platform.Scheduling;
using Meridian.Ui.Services;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// ViewModel for the Trading Hours page.
/// Fetches live market state from the calendar API; falls back to the same trading calendar
/// in-process when the backend is offline.
/// All status-banner logic, timezone handling, and holiday data loading live here.
/// </summary>
public sealed class TradingHoursViewModel : BindableBase
{
    private readonly ApiClientService _apiClient;

    // ── Status banner properties ──────────────────────────────────────────────────────
    private Brush _marketStatusDotFill = Brushes.Gray;
    public Brush MarketStatusDotFill { get => _marketStatusDotFill; private set => SetProperty(ref _marketStatusDotFill, value); }

    private string _marketStatusText = "--";
    public string MarketStatusText { get => _marketStatusText; private set => SetProperty(ref _marketStatusText, value); }

    private Brush _marketStatusTextForeground = Brushes.Gray;
    public Brush MarketStatusTextForeground { get => _marketStatusTextForeground; private set => SetProperty(ref _marketStatusTextForeground, value); }

    private string _marketStatusReasonText = string.Empty;
    public string MarketStatusReasonText { get => _marketStatusReasonText; private set => SetProperty(ref _marketStatusReasonText, value); }

    private string _nextSessionText = string.Empty;
    public string NextSessionText { get => _nextSessionText; private set => SetProperty(ref _nextSessionText, value); }

    private string _marketStatusTimeText = string.Empty;
    public string MarketStatusTimeText { get => _marketStatusTimeText; private set => SetProperty(ref _marketStatusTimeText, value); }

    private string _sessionBriefingToneLabel = "Calendar status";
    public string SessionBriefingToneLabel { get => _sessionBriefingToneLabel; private set => SetProperty(ref _sessionBriefingToneLabel, value); }

    private string _sessionBriefingTitle = "Loading session status";
    public string SessionBriefingTitle { get => _sessionBriefingTitle; private set => SetProperty(ref _sessionBriefingTitle, value); }

    private string _sessionBriefingDetail = "Loading the market calendar before projecting the next trading-desk handoff.";
    public string SessionBriefingDetail { get => _sessionBriefingDetail; private set => SetProperty(ref _sessionBriefingDetail, value); }

    private string _sessionBriefingTargetText = "Regular session: 9:30 AM - 4:00 PM ET";
    public string SessionBriefingTargetText { get => _sessionBriefingTargetText; private set => SetProperty(ref _sessionBriefingTargetText, value); }

    // ── Exchange row properties ───────────────────────────────────────────────────────
    private Brush _nyseRegularStatusDotFill = Brushes.Gray;
    public Brush NyseRegularStatusDotFill { get => _nyseRegularStatusDotFill; private set => SetProperty(ref _nyseRegularStatusDotFill, value); }

    private string _nyseRegularStatusText = "Closed";
    public string NyseRegularStatusText { get => _nyseRegularStatusText; private set => SetProperty(ref _nyseRegularStatusText, value); }

    private Brush _nyseRegularStatusForeground = Brushes.Gray;
    public Brush NyseRegularStatusForeground { get => _nyseRegularStatusForeground; private set => SetProperty(ref _nyseRegularStatusForeground, value); }

    private Brush _nasdaqRegularStatusDotFill = Brushes.Gray;
    public Brush NasdaqRegularStatusDotFill { get => _nasdaqRegularStatusDotFill; private set => SetProperty(ref _nasdaqRegularStatusDotFill, value); }

    private string _nasdaqRegularStatusText = "Closed";
    public string NasdaqRegularStatusText { get => _nasdaqRegularStatusText; private set => SetProperty(ref _nasdaqRegularStatusText, value); }

    private Brush _nasdaqRegularStatusForeground = Brushes.Gray;
    public Brush NasdaqRegularStatusForeground { get => _nasdaqRegularStatusForeground; private set => SetProperty(ref _nasdaqRegularStatusForeground, value); }

    // ── Holidays ──────────────────────────────────────────────────────────────────────
    private string _holidaysHeaderText = "US Market Holidays";
    public string HolidaysHeaderText { get => _holidaysHeaderText; private set => SetProperty(ref _holidaysHeaderText, value); }

    private bool _hasHolidays;
    public bool HasHolidays { get => _hasHolidays; private set => SetProperty(ref _hasHolidays, value); }

    private bool _isHolidayEmptyStateVisible = true;
    public bool IsHolidayEmptyStateVisible { get => _isHolidayEmptyStateVisible; private set => SetProperty(ref _isHolidayEmptyStateVisible, value); }

    private string _holidayEmptyStateTitle = "Loading holiday calendar";
    public string HolidayEmptyStateTitle { get => _holidayEmptyStateTitle; private set => SetProperty(ref _holidayEmptyStateTitle, value); }

    private string _holidayEmptyStateDetail = "Waiting for the workstation calendar to return this year's market closures.";
    public string HolidayEmptyStateDetail { get => _holidayEmptyStateDetail; private set => SetProperty(ref _holidayEmptyStateDetail, value); }

    private string _holidayReferenceText = string.Empty;
    /// <summary>How the listed closures compare with an independent exchange-hours reference.</summary>
    public string HolidayReferenceText { get => _holidayReferenceText; private set => SetProperty(ref _holidayReferenceText, value); }

    public ObservableCollection<HolidayDisplayItem> Holidays { get; } = new();

    public TradingHoursViewModel(ApiClientService apiClient)
    {
        _apiClient = apiClient;
    }

    // ── Lifecycle ─────────────────────────────────────────────────────────────────────

    public async Task LoadAsync(CancellationToken ct = default)
    {
        await LoadMarketStatusAsync(ct);
        await LoadHolidaysAsync(ct);
    }

    public void ApplyMarketStatusForTests(string state, string reason, DateTimeOffset? nextSession = null, bool isHalfDay = false)
    {
        UpdateStatusBanner(state, reason, nextSession, isHalfDay);
        UpdateSessionRows(state);
    }

    internal void ApplyHolidayCalendarForTests(IEnumerable<HolidayDisplayItem> holidays, int? year = null)
    {
        var calendarYear = year ?? DateTime.UtcNow.Year;
        HolidaysHeaderText = $"US Market Holidays ({calendarYear})";
        Holidays.Clear();

        foreach (var holiday in holidays)
        {
            Holidays.Add(holiday);
        }

        UpdateHolidayPresentation(
            "No US market holidays loaded",
            $"The calendar endpoint returned no usable {calendarYear} closure rows. Confirm exchange-holiday coverage before scheduling around market closures.");
    }

    internal void ApplyHolidayReferenceForTests(CalendarReferenceCheck? check) =>
        HolidayReferenceText = FormatHolidayReference(check);

    internal void ApplyHolidayCalendarUnavailableForTests(int? year = null)
    {
        var calendarYear = year ?? DateTime.UtcNow.Year;
        HolidaysHeaderText = $"US Market Holidays ({calendarYear})";
        Holidays.Clear();
        UpdateHolidayPresentation(
            "Holiday calendar unavailable",
            $"The workstation calendar did not return {calendarYear} market closures. Use the session status above before relying on holiday gates.");
    }

    // ── Data loading ──────────────────────────────────────────────────────────────────

    private async Task LoadMarketStatusAsync(CancellationToken ct = default)
    {
        try
        {
            var response = (await _apiClient.GetWithResponseAsync<CalendarStatusResponse>(UiApiRoutes.CalendarStatus)).DataOrLoggedNull("Load market calendar status");
            if (response?.Market is not null)
            {
                UpdateStatusBanner(
                    response.Market.State ?? "Closed",
                    response.Market.Reason ?? "",
                    response.Market.NextSessionStart,
                    response.Market.IsHalfDay);
                UpdateSessionRows(response.Market.State ?? "Closed");
                await ApplyBrokerSessionSupportAsync(response.Market.State ?? "Closed", response.Market.IsHalfDay);
                return;
            }
        }
        catch (Exception ex)
        {
            // Backend offline – fall through to local calculation
            global::Meridian.Wpf.Services.LoggingService.Instance.LogDebug(
                "Trading hours backend unavailable; using local calculation.",
                ("exception", ex.GetType().Name),
                ("message", ex.Message));
        }

        ApplyLocalMarketStatus(DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Uses the calendar the service itself uses, so holidays, early closes and overnight trading
    /// read the same when the service is unavailable.
    /// </summary>
    internal void ApplyLocalMarketStatus(DateTimeOffset now)
    {
        var status = new TradingCalendar().GetStatusAt(now);
        var state = status.State.ToString();
        UpdateStatusBanner(state, status.Reason, status.NextSessionStart, status.IsHalfDay);
        UpdateSessionRows(state);
    }

    /// <summary>
    /// Adds what the connected broker declares for a session that not every broker trades. The
    /// calendar says only that the exchanges are open.
    /// </summary>
    private async Task ApplyBrokerSessionSupportAsync(string state, bool isHalfDay)
    {
        if (state != "Overnight" && !(state == "AfterHours" && isHalfDay))
            return;
        try
        {
            var terms = (await _apiClient.GetWithResponseAsync<BrokerSessionTerms>(UiApiRoutes.ExecutionOrderTerms))
                .DataOrLoggedNull("Load broker session terms");
            ApplyBrokerSessionSupport(state, terms);
        }
        catch (Exception ex)
        {
            // The briefing already tells the operator to confirm with the broker.
            global::Meridian.Wpf.Services.LoggingService.Instance.LogDebug(
                "Broker session terms unavailable.",
                ("exception", ex.GetType().Name),
                ("message", ex.Message));
        }
    }

    internal void ApplyBrokerSessionSupport(string state, BrokerSessionTerms? terms)
    {
        var accepted = state == "Overnight" ? terms?.SupportsOvernightTrading : terms?.SupportsEarlyCloseLateSession;
        if (accepted is null || string.IsNullOrWhiteSpace(terms?.BrokerName))
            return;
        SessionBriefingDetail = accepted.Value && terms.SupportsExtendedHours != false
            ? $"{terms.BrokerName} accepts extended-hours limit orders in this session."
            : $"The exchanges are open, but {terms.BrokerName} orders are blocked in this session through this connection.";
    }

    private void UpdateStatusBanner(string state, string reason, DateTimeOffset? nextSession, bool isHalfDay = false)
    {
        var (label, dotColor, textColor) = state switch
        {
            "Open" => ("Open", GetResource("SuccessColorBrush", Brushes.LimeGreen), GetResource("SuccessColorBrush", Brushes.LimeGreen)),
            "PreMarket" => ("Pre-Market", GetResource("InfoColorBrush", Brushes.CornflowerBlue), GetResource("InfoColorBrush", Brushes.CornflowerBlue)),
            "AfterHours" => ("After-Hours", GetResource("WarningColorBrush", Brushes.Orange), GetResource("WarningColorBrush", Brushes.Orange)),
            "Overnight" => ("Overnight", GetResource("WarningColorBrush", Brushes.Orange), GetResource("WarningColorBrush", Brushes.Orange)),
            _ => ("Closed", GetResource("ErrorColorBrush", Brushes.Red), GetResource("ErrorColorBrush", Brushes.Red))
        };

        MarketStatusDotFill = dotColor;
        MarketStatusText = label;
        MarketStatusTextForeground = textColor;
        MarketStatusReasonText = reason;
        MarketStatusTimeText = $"As of {Meridian.Ui.Services.FormatHelpers.FormatDisplayTimestamp(DateTimeOffset.UtcNow, "HH:mm")}";
        NextSessionText = FormatNextSessionText(nextSession);

        var briefing = BuildSessionBriefing(state, reason, NextSessionText, isHalfDay);
        SessionBriefingToneLabel = briefing.ToneLabel;
        SessionBriefingTitle = briefing.Title;
        SessionBriefingDetail = briefing.Detail;
        SessionBriefingTargetText = briefing.TargetText;
    }

    private void UpdateSessionRows(string state)
    {
        var isOpen = state == "Open";
        var openBrush = GetResource("SuccessColorBrush", Brushes.LimeGreen);
        var closedBrush = GetResource("ErrorColorBrush", Brushes.Red);

        NyseRegularStatusDotFill = isOpen ? openBrush : closedBrush;
        NyseRegularStatusText = isOpen ? "Open" : "Closed";
        NyseRegularStatusForeground = isOpen ? openBrush : closedBrush;

        NasdaqRegularStatusDotFill = isOpen ? openBrush : closedBrush;
        NasdaqRegularStatusText = isOpen ? "Open" : "Closed";
        NasdaqRegularStatusForeground = isOpen ? openBrush : closedBrush;
    }

    private async Task LoadHolidaysAsync(CancellationToken ct = default)
    {
        var year = DateTime.UtcNow.Year;
        HolidaysHeaderText = $"US Market Holidays ({year})";
        HolidayReferenceText = string.Empty;
        UpdateHolidayPresentation(
            "Loading holiday calendar",
            "Waiting for the workstation calendar to return this year's market closures.");

        try
        {
            var response = (await _apiClient.GetWithResponseAsync<CalendarHolidaysResponse>(
                $"{UiApiRoutes.CalendarHolidays}?year={year}")).DataOrLoggedNull("Load market holiday calendar");
            if (response?.Holidays is not null)
            {
                HolidayReferenceText = FormatHolidayReference(response.ReferenceCheck);
                Holidays.Clear();
                foreach (var h in response.Holidays)
                {
                    if (DateOnly.TryParse(h.Date, out var date))
                    {
                        Holidays.Add(new HolidayDisplayItem
                        {
                            DateText = $"{date:MMM d} ({date:ddd})",
                            Name = h.Name ?? string.Empty
                        });
                    }
                }
                UpdateHolidayPresentation(
                    "No US market holidays loaded",
                    $"The calendar endpoint returned no usable {year} closure rows. Confirm exchange-holiday coverage before scheduling around market closures.");
                return;
            }
        }
        catch (Exception ex)
        {
            // Fall through – show empty list
            global::Meridian.Wpf.Services.LoggingService.Instance.LogDebug(
                "Market holiday load failed; showing empty list.",
                ("exception", ex.GetType().Name),
                ("message", ex.Message));
        }

        Holidays.Clear();
        UpdateHolidayPresentation(
            "Holiday calendar unavailable",
            $"The workstation calendar did not return {year} market closures. Use the session status above before relying on holiday gates.");
    }

    // ── Helpers ───────────────────────────────────────────────────────────────────────

    private static TimeZoneInfo GetEasternTimeZone()
    {
        try
        { return TimeZoneInfo.FindSystemTimeZoneById("America/New_York"); }
        catch { return TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"); }
    }

    private static string FormatHolidayReference(CalendarReferenceCheck? check)
    {
        if (check is null)
        {
            return string.Empty;
        }

        var summary = check.Status switch
        {
            "Agrees" => $"Closures, early closes and regular hours match {check.Source} through {check.ComparedThrough}.",
            "Differs" => $"This calendar differs from {check.Source}. Check these dates before scheduling around them.",
            _ => $"Not checked: {check.Source} does not cover this year."
        };
        return string.Join(Environment.NewLine,
            [summary, .. (check.Differences ?? []).Select(static item => item.From == item.Through
                ? $"{item.From}: {item.Detail}"
                : $"{item.From} to {item.Through}: {item.Detail}")]);
    }

    private static string FormatNextSessionText(DateTimeOffset? nextSession)
    {
        if (!nextSession.HasValue)
        {
            return string.Empty;
        }

        var eastern = GetEasternTimeZone();
        var local = TimeZoneInfo.ConvertTime(nextSession.Value, eastern);
        return $"Next session: {local:ddd, MMM d} at {local:h:mm tt} ET";
    }

    private static SessionBriefing BuildSessionBriefing(string state, string reason, string nextSessionText, bool isHalfDay)
    {
        var reasonText = string.IsNullOrWhiteSpace(reason) ? "Calendar status is available." : reason.Trim();

        return state switch
        {
            "Open" => new SessionBriefing(
                "Live risk window",
                "Regular session is active",
                "Monitor blotter, position drift, and provider latency before routing risk-sensitive work.",
                "Regular session: 9:30 AM - 4:00 PM ET"),
            "PreMarket" => new SessionBriefing(
                "Pre-market staging",
                "Extended session is active before the open",
                "Confirm watchlists, liquidity, and backfill freshness before the regular session starts.",
                "Pre-market: 4:00 AM - 9:30 AM ET"),
            "AfterHours" when isHalfDay => new SessionBriefing(
                "Early-close late session",
                "Late session is active after the early close",
                "Not every broker trades in this session. Confirm the broker accepts orders before routing.",
                "Late session: 1:00 PM - 5:00 PM ET"),
            "AfterHours" => new SessionBriefing(
                "After-hours review",
                "Extended session is active after the close",
                "Review late fills, reconciliation notes, and overnight Strategy handoffs before the next open.",
                "After-hours: 4:00 PM - 8:00 PM ET (1:00 PM - 5:00 PM after an early close)"),
            "Overnight" => new SessionBriefing(
                "Overnight trading",
                "Overnight session is active",
                "Liquidity is thin and only limit orders are accepted. Confirm the broker accepts overnight orders before routing.",
                "Overnight: 9:00 PM - 4:00 AM ET"),
            _ => new SessionBriefing(
                "Closed planning",
                "Regular trading is closed",
                string.IsNullOrWhiteSpace(nextSessionText)
                    ? $"{reasonText} Review overnight Strategy, queued backfills, and staged orders before the next open."
                    : $"{nextSessionText}. Review overnight Strategy, queued backfills, and staged orders before the open.",
                "Regular session: 9:30 AM - 4:00 PM ET")
        };
    }

    private void UpdateHolidayPresentation(string emptyTitle, string emptyDetail)
    {
        var hasHolidays = Holidays.Count > 0;
        HasHolidays = hasHolidays;
        IsHolidayEmptyStateVisible = !hasHolidays;
        HolidayEmptyStateTitle = emptyTitle;
        HolidayEmptyStateDetail = emptyDetail;
    }

    private static Brush GetResource(string key, Brush fallback) =>
        System.Windows.Application.Current?.TryFindResource(key) as Brush ?? fallback;

    // ── Nested display model ──────────────────────────────────────────────────────────

    /// <summary>
    /// Presents a market holiday's date, name, trading state, reason, and next session.
    /// </summary>
    public sealed class HolidayDisplayItem
    {
        public string DateText { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
    }

    private sealed record SessionBriefing(
        string ToneLabel,
        string Title,
        string Detail,
        string TargetText);
}

// Calendar API response DTOs (kept in this file — only used by this ViewModel)
internal sealed class CalendarStatusResponse
{
    [JsonPropertyName("market")]
    public CalendarMarketInfo? Market { get; set; }
}

internal sealed class CalendarMarketInfo
{
    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("reason")]
    public string? Reason { get; set; }

    [JsonPropertyName("isHalfDay")]
    public bool IsHalfDay { get; set; }

    [JsonPropertyName("nextSessionStart")]
    public DateTimeOffset? NextSessionStart { get; set; }
}

/// <summary>The session part of the order terms the connected broker declares.</summary>
internal sealed class BrokerSessionTerms
{
    [JsonPropertyName("brokerName")]
    public string? BrokerName { get; set; }

    [JsonPropertyName("supportsExtendedHours")]
    public bool? SupportsExtendedHours { get; set; }

    [JsonPropertyName("supportsOvernightTrading")]
    public bool? SupportsOvernightTrading { get; set; }

    [JsonPropertyName("supportsEarlyCloseLateSession")]
    public bool? SupportsEarlyCloseLateSession { get; set; }
}

internal sealed class CalendarHolidaysResponse
{
    [JsonPropertyName("holidays")]
    public List<CalendarHolidayItem>? Holidays { get; set; }

    [JsonPropertyName("referenceCheck")]
    public CalendarReferenceCheck? ReferenceCheck { get; set; }
}

internal sealed class CalendarReferenceCheck
{
    [JsonPropertyName("source")]
    public string? Source { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("comparedThrough")]
    public string? ComparedThrough { get; set; }

    [JsonPropertyName("differences")]
    public List<CalendarReferenceDifference>? Differences { get; set; }
}

internal sealed class CalendarReferenceDifference
{
    [JsonPropertyName("from")]
    public string? From { get; set; }

    [JsonPropertyName("through")]
    public string? Through { get; set; }

    [JsonPropertyName("detail")]
    public string? Detail { get; set; }
}

internal sealed class CalendarHolidayItem
{
    [JsonPropertyName("date")]
    public string? Date { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }
}
