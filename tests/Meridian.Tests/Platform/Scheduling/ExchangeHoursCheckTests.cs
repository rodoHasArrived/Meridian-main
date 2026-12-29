using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Platform.Scheduling;
using Xunit;

namespace Meridian.Tests.Platform.Scheduling;

/// <summary>
/// Meridian's US equity calendar against LEAN's published exchange hours: the shipped comparison,
/// the differences it must find, and the files it must refuse.
/// </summary>
public sealed class ExchangeHoursCheckTests
{
    private static readonly TradingCalendar Calendar = new();

    [Fact]
    public void ShippedReference_AgreesOnEveryTradingDayEarlyCloseAndRegularSession()
    {
        var reference = LeanUsEquityHours.Pinned;

        var report = ExchangeHoursCheck.Compare(Calendar, reference, DateOnly.MinValue, DateOnly.MaxValue);

        report.Differences.Should().OnlyContain(item => item.Kind == ExchangeHoursDifferenceKind.ReferenceError,
            "a closure Meridian does not know turns into a missing bar, and one it invents hides a session");
        report.Status.Should().Be(ExchangeHoursCheckStatus.Agrees);
        report.ReferenceVersion.Should().Be(LeanUsEquityHours.UpstreamCommit);
        report.ComparedFrom.Should().Be(new DateOnly(1998, 1, 1));
        report.ComparedThrough.Should().Be(new DateOnly(2028, 12, 25), "LEAN says nothing about later dates");
        report.EarlyClosesComparedFrom.Should().Be(new DateOnly(1999, 1, 1));
        report.TradingDays.Should().Be(Calendar.GetTradingDayCount(new(1998, 1, 1), new(2028, 12, 25)));
    }

    [Fact]
    public void ShippedReference_AgreesOnOvernightAndEarlyCloseLateSessions()
    {
        ExchangeHoursCheck.Compare(Calendar, LeanUsEquityHours.Pinned, new(2026, 1, 1), new(2028, 12, 25))
            .Differences.Should().BeEmpty();
        LeanUsEquityHours.Pinned.SegmentsOn(new DateOnly(2026, 12, 24)).Should().Contain(
            new ExchangeHoursSegment("overnight", TimeSpan.FromHours(-3), TimeSpan.FromHours(4)));
    }

    [Fact]
    public void ExtendedHoursDifference_IsReportedWithoutMakingTheCalendarsDisagree()
    {
        var reference = Altered(root => Database(root)["schedules"]!["equity-usa"]![1]!["monday-friday"]![0]!["start"] = "-04:00:00");

        var report = ExchangeHoursCheck.Compare(Calendar, reference, new(2026, 12, 1), new(2026, 12, 31));

        report.Status.Should().Be(ExchangeHoursCheckStatus.Agrees, "overnight hours do not change which days trade");
        report.Differences.Should().ContainSingle().Which.Should().Be(
            new ExchangeHoursDifference(ExchangeHoursDifferenceKind.ExtendedHours, new(2026, 12, 7), new(2026, 12, 31), 17,
                "overnight on full days: LEAN 20:00 (evening before)-04:00 ET, Meridian 21:00 (evening before)-04:00 ET."));
    }

    [Fact]
    public void KnownLeanError_IsShownButOnlyExcusesThatDateAndDifference()
    {
        var known = ExchangeHoursCheck.Compare(Calendar, LeanUsEquityHours.Pinned, new(1999, 12, 1), new(1999, 12, 31));
        known.Status.Should().Be(ExchangeHoursCheckStatus.Agrees);
        var difference = known.Differences.Should().ContainSingle().Subject;
        difference.Kind.Should().Be(ExchangeHoursDifferenceKind.ReferenceError);
        difference.From.Should().Be(new DateOnly(1999, 12, 31));
        difference.Detail.Should().Contain("RG99-233");

        var corrected = Altered(root => Early(root).Add("19991231"));
        ExchangeHoursCheck.Compare(Calendar, corrected, new(1999, 12, 1), new(1999, 12, 31)).Differences.Should().BeEmpty();

        var closed = Altered(root => Closed(root).Add("19991231"));
        ExchangeHoursCheck.Compare(Calendar, closed, new(1999, 12, 1), new(1999, 12, 31)).Status
            .Should().Be(ExchangeHoursCheckStatus.Differs);
    }

    [Fact]
    public void NewUpstreamClosure_IsReportedAsASessionMeridianWouldWronglyExpect()
    {
        var reference = Altered(root => Closed(root).Add("20270317"));

        var report = ExchangeHoursCheck.Compare(Calendar, reference, new(2027, 1, 1), new(2027, 12, 31));

        report.Status.Should().Be(ExchangeHoursCheckStatus.Differs);
        report.Differences.Single(item => item.Kind != ExchangeHoursDifferenceKind.ExtendedHours).Should().Be(
            new ExchangeHoursDifference(ExchangeHoursDifferenceKind.ClosureMissing, new(2027, 3, 17), new(2027, 3, 17), 1,
                "LEAN is closed; Meridian expects a session."));
        report.ReferenceVersion.Should().StartWith("sha256:").And.NotContain(LeanUsEquityHours.UpstreamCommit,
            "a changed file must not be reported as the pinned one");
    }

    [Fact]
    public void ClosureMissingUpstream_IsReportedAsExtraRatherThanIgnored()
    {
        var reference = Altered(root => Remove(Closed(root), "20270215"));

        ExchangeHoursCheck.Compare(Calendar, reference, new(2027, 2, 15), new(2027, 2, 15))
            .Differences.Should().ContainSingle().Which.Kind.Should().Be(ExchangeHoursDifferenceKind.ClosureExtra);
    }

    [Fact]
    public void EarlyCloseChanges_AreReportedInBothDirections()
    {
        var reference = Altered(root =>
        {
            var early = Early(root);
            Remove(early, "20271126");
            early.Add("20270706");
        });

        ExchangeHoursCheck.Compare(Calendar, reference, new(2027, 7, 1), new(2027, 12, 31)).Differences
            .Where(item => item.Kind != ExchangeHoursDifferenceKind.ExtendedHours)
            .Select(item => (item.Kind, item.From)).Should().Equal(
                (ExchangeHoursDifferenceKind.EarlyCloseMissing, new DateOnly(2027, 7, 6)),
                (ExchangeHoursDifferenceKind.EarlyCloseExtra, new DateOnly(2027, 11, 26)));
    }

    [Fact]
    public void ChangedRegularClose_MakesTheCalendarsDiffer()
    {
        var reference = Altered(root => Database(root)["schedules"]!["equity-usa"]![0]!["monday-friday"]![1]!["end"] = "16:30:00");

        var report = ExchangeHoursCheck.Compare(Calendar, reference, new(2025, 3, 3), new(2025, 3, 7));

        report.Status.Should().Be(ExchangeHoursCheckStatus.Differs);
        report.Differences.Single(item => item.Kind == ExchangeHoursDifferenceKind.RegularHours).Should().Be(
            new ExchangeHoursDifference(ExchangeHoursDifferenceKind.RegularHours, new(2025, 3, 3), new(2025, 3, 7), 5,
                "regular on full days: LEAN 09:30-16:30 ET, Meridian 09:30-16:00 ET."));
    }

    [Fact]
    public void DatesOutsideTheReference_AreNotCheckedRatherThanAssumedToAgree()
    {
        var reference = LeanUsEquityHours.Pinned;

        var before = ExchangeHoursCheck.Compare(Calendar, reference, new(1990, 1, 1), new(1990, 12, 31));
        before.Status.Should().Be(ExchangeHoursCheckStatus.NotCovered);
        before.ComparedFrom.Should().BeNull();

        var partial = ExchangeHoursCheck.Compare(Calendar, reference, new(2028, 1, 1), new(2030, 12, 31));
        partial.ComparedThrough.Should().Be(new DateOnly(2028, 12, 25));
        partial.RequestedThrough.Should().Be(new DateOnly(2030, 12, 31));

        ((Action)(() => reference.IsClosed(new DateOnly(2029, 1, 1)))).Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void YearWithNoPublishedEarlyCloses_DoesNotTurnMeridianHalfDaysIntoDifferences()
    {
        Calendar.IsHalfDay(new DateOnly(1998, 11, 27)).Should().BeTrue();

        var report = ExchangeHoursCheck.Compare(Calendar, LeanUsEquityHours.Pinned, new(1998, 1, 1), new(1998, 12, 31));

        report.Status.Should().Be(ExchangeHoursCheckStatus.Agrees);
        report.EarlyClosesComparedFrom.Should().BeNull("LEAN lists no 1998 early closes, so they were not checked");
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"entries":{"Equity-usa-[*]":{"holidays":["1/1/2026"]}}}""")]
    [InlineData("""{"3":{}}""")]
    [InlineData("""{"2":{"entries":{"equity":[]}}}""")]
    public void UnsupportedFile_IsRefused(string content)
    {
        ((Action)(() => LeanUsEquityHours.Parse(Encoding.UTF8.GetBytes(content)))).Should().Throw<FormatException>();
    }

    [Fact]
    public void FeatureMeridianDoesNotRead_IsRefusedBecauseItCouldHideAClosure()
    {
        var perDateHours = () => Altered(root => Database(root)["calendars"]!["equity-usa"]!["hours"] = new JsonArray());
        var secondCalendar = () => Altered(root => Database(root)["entries"]!["equity"]![0]!["calendars"]!.AsArray().Add("other"));
        var unknownDay = () => Altered(root => Database(root)["calendars"]!["equity-usa"]!["days"]!["lateopen"] = new JsonArray("20260105"));

        perDateHours.Should().Throw<FormatException>().WithMessage("*'hours'*");
        secondCalendar.Should().Throw<FormatException>().WithMessage("*exactly one calendar*");
        unknownDay.Should().Throw<FormatException>().WithMessage("*'lateopen'*");
    }

    [Fact]
    public void HistoricalSessionSchedule_ExcludesHurricaneSandy()
    {
        var schedule = new HistoricalSessionScheduleResolver(null).UsSessions(new(2012, 10, 26), new(2012, 11, 1));

        schedule.Sessions.Should().Equal(new DateOnly(2012, 10, 26), new DateOnly(2012, 10, 31), new DateOnly(2012, 11, 1));
        schedule.Calendar.Should().Be("us-equity-sessions-v2", "a receipt measured against the old sessions must stay distinguishable");
    }

    private static LeanUsEquityHours Altered(Action<JsonNode> change)
    {
        using var stream = typeof(LeanUsEquityHours).Assembly
            .GetManifestResourceStream("Meridian.Platform.lean-us-equity-market-hours.json")!;
        var root = JsonNode.Parse(stream)!;
        change(root);
        var content = Encoding.UTF8.GetBytes(root.ToJsonString());
        var reference = LeanUsEquityHours.Parse(content);
        reference.Version.Should().Be($"sha256:{Sha256Digest.Compute(content)}");
        return reference;
    }

    private static JsonNode Database(JsonNode root) => root["2"]!;

    private static JsonArray Closed(JsonNode root) => Database(root)["calendars"]!["equity-usa"]!["days"]!["closed"]!.AsArray();

    private static JsonArray Early(JsonNode root) => Database(root)["calendars"]!["equity-usa"]!["days"]!["earlyclose"]!.AsArray();

    private static void Remove(JsonArray dates, string date) =>
        dates.Remove(dates.Single(item => item!.GetValue<string>() == date)).Should().BeTrue();
}
