using Meridian.Ui.Services;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class TradingHoursViewModelTests
{
    [Fact]
    public void ApplyMarketStatusForTests_WhenRegularSessionOpen_ProjectsLiveRiskBriefing()
    {
        WpfTestThread.Run(() =>
        {
            var viewModel = CreateSubject();

            viewModel.ApplyMarketStatusForTests("Open", "Regular trading session");

            viewModel.MarketStatusText.Should().Be("Open");
            viewModel.NyseRegularStatusText.Should().Be("Open");
            viewModel.NasdaqRegularStatusText.Should().Be("Open");
            viewModel.SessionBriefingToneLabel.Should().Be("Live risk window");
            viewModel.SessionBriefingTitle.Should().Be("Regular session is active");
            viewModel.SessionBriefingDetail.Should().Contain("Monitor blotter");
            viewModel.SessionBriefingTargetText.Should().Be("Regular session: 9:30 AM - 4:00 PM ET");
        });
    }

    [Fact]
    public void ApplyMarketStatusForTests_WhenPremarket_ProjectsStagingBriefingAndClosedRegularRows()
    {
        WpfTestThread.Run(() =>
        {
            var viewModel = CreateSubject();

            viewModel.ApplyMarketStatusForTests("PreMarket", "Pre-market session");

            viewModel.MarketStatusText.Should().Be("Pre-Market");
            viewModel.NyseRegularStatusText.Should().Be("Closed");
            viewModel.NasdaqRegularStatusText.Should().Be("Closed");
            viewModel.SessionBriefingToneLabel.Should().Be("Pre-market staging");
            viewModel.SessionBriefingTitle.Should().Be("Extended session is active before the open");
            viewModel.SessionBriefingTargetText.Should().Be("Pre-market: 4:00 AM - 9:30 AM ET");
        });
    }

    [Fact]
    public void ApplyMarketStatusForTests_WhenClosedWithNextSession_ProjectsNextOpenBriefing()
    {
        WpfTestThread.Run(() =>
        {
            var viewModel = CreateSubject();
            var nextSession = new DateTimeOffset(2026, 4, 27, 13, 30, 0, TimeSpan.Zero);

            viewModel.ApplyMarketStatusForTests("Closed", "Outside trading hours", nextSession);

            viewModel.MarketStatusText.Should().Be("Closed");
            viewModel.NextSessionText.Should().Be("Next session: Mon, Apr 27 at 9:30 AM ET");
            viewModel.SessionBriefingToneLabel.Should().Be("Closed planning");
            viewModel.SessionBriefingDetail.Should().Contain("Next session: Mon, Apr 27 at 9:30 AM ET");
            viewModel.SessionBriefingDetail.Should().Contain("overnight Strategy");
            viewModel.SessionBriefingDetail.Should().NotContain("overnight research");
            viewModel.SessionBriefingDetail.Should().Contain("staged orders");
        });
    }

    [Theory]
    [InlineData("2026-12-25T15:00:00Z", "Closed", "Closed planning")] // Christmas, not a regular Friday session
    [InlineData("2026-12-24T18:30:00Z", "After-Hours", "Early-close late session")]
    [InlineData("2026-12-24T22:30:00Z", "Closed", "Closed planning")]
    [InlineData("2026-12-23T18:30:00Z", "Open", "Live risk window")]
    [InlineData("2026-12-23T21:30:00Z", "After-Hours", "After-hours review")]
    [InlineData("2026-12-08T03:00:00Z", "Overnight", "Overnight trading")]
    public void ApplyLocalMarketStatus_WhenServiceIsUnavailable_UsesTheTradingCalendar(string at, string text, string tone)
    {
        WpfTestThread.Run(() =>
        {
            var viewModel = CreateSubject();

            viewModel.ApplyLocalMarketStatus(DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture));

            viewModel.MarketStatusText.Should().Be(text);
            viewModel.SessionBriefingToneLabel.Should().Be(tone);
        });
    }

    [Fact]
    public void ApplyBrokerSessionSupport_EarlyCloseLateSession_StatesTheBrokersDeclaration()
    {
        WpfTestThread.Run(() =>
        {
            var viewModel = CreateSubject();
            viewModel.ApplyMarketStatusForTests("AfterHours", "After-hours session", isHalfDay: true);
            viewModel.SessionBriefingDetail.Should().Contain("Confirm the broker accepts orders");

            viewModel.ApplyBrokerSessionSupport("AfterHours",
                new BrokerSessionTerms { BrokerName = "Alpaca", SupportsExtendedHours = true, SupportsOvernightTrading = true, SupportsEarlyCloseLateSession = false });
            viewModel.SessionBriefingDetail.Should().Contain("Alpaca orders are blocked");

            viewModel.ApplyBrokerSessionSupport("AfterHours",
                new BrokerSessionTerms { BrokerName = "Interactive Brokers", SupportsExtendedHours = true, SupportsEarlyCloseLateSession = true });
            viewModel.SessionBriefingDetail.Should().Contain("Interactive Brokers accepts");
        });
    }

    [Fact]
    public void ApplyMarketStatusForTests_WhenUnknownState_UsesClosedPlanningFallback()
    {
        WpfTestThread.Run(() =>
        {
            var viewModel = CreateSubject();

            viewModel.ApplyMarketStatusForTests("Halted", "Calendar API returned an unknown state");

            viewModel.MarketStatusText.Should().Be("Closed");
            viewModel.SessionBriefingToneLabel.Should().Be("Closed planning");
            viewModel.SessionBriefingDetail.Should().Contain("Calendar API returned an unknown state");
        });
    }

    [Fact]
    public void ApplyHolidayCalendarForTests_WhenRowsExist_HidesHolidayEmptyState()
    {
        WpfTestThread.Run(() =>
        {
            var viewModel = CreateSubject();

            viewModel.ApplyHolidayCalendarForTests(
                [
                    new TradingHoursViewModel.HolidayDisplayItem
                    {
                        DateText = "Jan 1 (Thu)",
                        Name = "New Year's Day"
                    }
                ],
                2026);

            viewModel.HolidaysHeaderText.Should().Be("US Market Holidays (2026)");
            viewModel.HasHolidays.Should().BeTrue();
            viewModel.IsHolidayEmptyStateVisible.Should().BeFalse();
            viewModel.Holidays.Should().ContainSingle(item => item.Name == "New Year's Day");
        });
    }

    [Fact]
    public void ApplyHolidayCalendarForTests_WhenNoRows_ShowsCoverageGuidance()
    {
        WpfTestThread.Run(() =>
        {
            var viewModel = CreateSubject();

            viewModel.ApplyHolidayCalendarForTests([], 2026);

            viewModel.HasHolidays.Should().BeFalse();
            viewModel.IsHolidayEmptyStateVisible.Should().BeTrue();
            viewModel.HolidayEmptyStateTitle.Should().Be("No US market holidays loaded");
            viewModel.HolidayEmptyStateDetail.Should().Contain("2026 closure rows");
            viewModel.HolidayEmptyStateDetail.Should().Contain("exchange-holiday coverage");
        });
    }

    [Fact]
    public void ApplyHolidayCalendarUnavailableForTests_ShowsFallbackGuidance()
    {
        WpfTestThread.Run(() =>
        {
            var viewModel = CreateSubject();

            viewModel.ApplyHolidayCalendarUnavailableForTests(2026);

            viewModel.HasHolidays.Should().BeFalse();
            viewModel.IsHolidayEmptyStateVisible.Should().BeTrue();
            viewModel.HolidayEmptyStateTitle.Should().Be("Holiday calendar unavailable");
            viewModel.HolidayEmptyStateDetail.Should().Contain("session status above");
            viewModel.Holidays.Should().BeEmpty();
        });
    }

    [Fact]
    public void ApplyHolidayReferenceForTests_SeparatesAgreementFromWhatWasNotChecked()
    {
        WpfTestThread.Run(() =>
        {
            var viewModel = CreateSubject();

            viewModel.ApplyHolidayReferenceForTests(new CalendarReferenceCheck
            {
                Source = "QuantConnect LEAN exchange hours",
                Status = "Agrees",
                ComparedThrough = "2026-12-31",
                Differences = [new() { From = "2026-12-07", Through = "2026-12-31", Detail = "overnight differs." }]
            });
            viewModel.HolidayReferenceText.Should().Contain("match QuantConnect LEAN exchange hours through 2026-12-31")
                .And.Contain("2026-12-07 to 2026-12-31: overnight differs.");

            viewModel.ApplyHolidayReferenceForTests(new CalendarReferenceCheck { Source = "LEAN", Status = "NotCovered" });
            viewModel.HolidayReferenceText.Should().StartWith("Not checked").And.NotContain("match");

            viewModel.ApplyHolidayReferenceForTests(null);
            viewModel.HolidayReferenceText.Should().BeEmpty();
        });
    }

    [Fact]
    public void TradingHoursPageSource_BindsSessionBriefing()
    {
        var xaml = File.ReadAllText(GetRepositoryFilePath(@"src\Meridian.Wpf\Views\TradingHoursPage.xaml"));

        xaml.Should().Contain("TradingHoursMarketStatusCard");
        xaml.Should().Contain("TradingHoursSessionBriefingTone");
        xaml.Should().Contain("TradingHoursSessionBriefingTitle");
        xaml.Should().Contain("TradingHoursSessionBriefingDetail");
        xaml.Should().Contain("TradingHoursSessionBriefingTarget");
        xaml.Should().Contain("TradingHoursHolidayRows");
        xaml.Should().Contain("TradingHoursHolidayEmptyState");
        xaml.Should().Contain("TradingHoursHolidayEmptyStateTitle");
        xaml.Should().Contain("TradingHoursHolidayEmptyStateDetail");
        xaml.Should().Contain("{Binding SessionBriefingToneLabel}");
        xaml.Should().Contain("{Binding SessionBriefingTitle}");
        xaml.Should().Contain("{Binding SessionBriefingDetail}");
        xaml.Should().Contain("{Binding SessionBriefingTargetText}");
        xaml.Should().Contain("{Binding HasHolidays");
        xaml.Should().Contain("{Binding IsHolidayEmptyStateVisible");
        xaml.Should().Contain("{Binding HolidayEmptyStateTitle}");
        xaml.Should().Contain("{Binding HolidayEmptyStateDetail}");
        xaml.Should().Contain("{Binding HolidayReferenceText}");
    }

    private static TradingHoursViewModel CreateSubject() =>
        new(ApiClientService.Instance);

    private static string GetRepositoryFilePath(string relativePath)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate repository file '{relativePath}' from '{AppContext.BaseDirectory}'.");
    }
}
