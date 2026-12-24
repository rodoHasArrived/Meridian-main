using System.Text.Json;
using FluentAssertions;
using Meridian.Identity.Auth;
using Xunit;

namespace Meridian.Tests.Integration.EndpointTests;

[Trait("Category", "Integration")]
public sealed class CalendarEndpointTests(EndpointTestFixture fixture) : IClassFixture<EndpointTestFixture>
{
    [Fact]
    public async Task Holidays_NameTheUnscheduledClosureAndReportTheReferenceCheck()
    {
        using var body = await GetAsync("/api/calendar/holidays?year=2018");

        body.RootElement.GetProperty("holidays").EnumerateArray().Should().Contain(item =>
            item.GetProperty("date").GetString() == "2018-12-05"
            && item.GetProperty("name").GetString() == "National Day of Mourning for President George H. W. Bush");
        var check = body.RootElement.GetProperty("referenceCheck");
        check.GetProperty("status").GetString().Should().Be("Agrees");
        check.GetProperty("comparedThrough").GetString().Should().Be("2018-12-31");
        check.GetProperty("differences").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Holidays_YearTheReferenceDoesNotCover_SaysNotCovered()
    {
        using var body = await GetAsync("/api/calendar/holidays?year=2035");

        body.RootElement.GetProperty("holidayCount").GetInt32().Should().BeGreaterThan(0);
        body.RootElement.GetProperty("referenceCheck").GetProperty("status").GetString().Should().Be("NotCovered");
    }

    private async Task<JsonDocument> GetAsync(string url)
    {
        using var client = fixture.CreatePermittedClient(UserPermission.ViewStrategies);
        var response = await client.GetAsync(url);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }
}
