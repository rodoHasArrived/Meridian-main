using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Meridian.Tests.Application.Commands;

public sealed class ExchangeCalendarCliTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("meridian-calendar-check-");

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public async Task CalendarCheck_AgreesWithTheShippedReferenceAndRetainsEvidence()
    {
        var exit = await ExternalEngineCli.RunAsync(["--calendar-check", "--output", _root.FullName]);

        exit.Should().Be(0);
        using var evidence = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_root.FullName, "exchange-calendar-check.json")));
        evidence.RootElement.GetProperty("status").GetString().Should().Be("Agrees");
        evidence.RootElement.GetProperty("comparedFrom").GetString().Should().Be("1998-01-01");
        evidence.RootElement.GetProperty("differences").EnumerateArray()
            .Should().OnlyContain(item => item.GetProperty("kind").GetString() == "ReferenceError");
    }

    [Theory]
    [InlineData("--from", "1990-01-01", "--to", "1990-12-31")]
    [InlineData("--from", "12/24/2026")]
    [InlineData("--from")]
    [InlineData("--from", "2026-02-01", "--to", "2026-01-01")]
    [InlineData("--lean-market-hours", "/does/not/exist.json")]
    [InlineData("--lean-market-hours")]
    [InlineData("--lean-market-hours", "")]
    [InlineData("--lean-market-hours", "--from", "2026-01-01")]
    [InlineData("--output")]
    [InlineData("--output", "--from", "2026-01-01")]
    public async Task CalendarCheck_NothingCheckedIsNeverSuccess(params string[] options)
    {
        (await ExternalEngineCli.RunAsync(["--calendar-check", .. options])).Should().Be(2);
    }

    [Fact]
    public async Task CalendarCheck_OlderLeanFormatIsRefused()
    {
        var file = Path.Combine(_root.FullName, "market-hours-database.json");
        await File.WriteAllTextAsync(file, """{"entries":{"Equity-usa-[*]":{"holidays":["1/1/2026"]}}}""");

        (await ExternalEngineCli.RunAsync(["--calendar-check", "--lean-market-hours", file])).Should().Be(2);
    }

    [Fact]
    public async Task CalendarCheck_UpstreamClosureMeridianDoesNotKnowFailsTheCheck()
    {
        var file = Path.Combine(_root.FullName, "market-hours.json");
        await File.WriteAllTextAsync(file, """
            {"2":{
              "calendars":{"c":{"days":{"closed":["20260101","20260309"],"earlyclose":["20260310"]}}},
              "schedules":{"s":[{
                "monday-friday":[{"start":"09:30:00","end":"16:00:00","state":"market"}],
                "earlyclose":[{"start":"09:30:00","end":"13:00:00","state":"market"}]}]},
              "entries":{"equity":[{"market":"usa","tickers":["*"],"dataTimeZone":"America/New_York",
                "exchangeTimeZone":"America/New_York","calendars":["c"],"schedule":"s"}]}}}
            """);

        (await ExternalEngineCli.RunAsync(["--calendar-check", "--lean-market-hours", file, "--from", "2026-03-09"])).Should().Be(6);
    }
}
