using System.Net;
using FluentAssertions;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// One workstation page load needs about 50 reads. The seeded demo's own operator gets the per-person
/// read budget on this machine; every other caller without a session keeps the small one.
/// </summary>
public sealed class DemoOperatorReadBudgetTests
{
    private const int SmallBudget = 120;
    private const int DemoReadBudget = 600;

    [Fact]
    public async Task DemoOperatorOnThisMachine_CanReloadTheWorkstationWithinAMinute()
        => (await CountAcceptedAsync(DemoReadBudget + 1, demo: true, IPAddress.Loopback, HttpMethods.Get))
            .Should().Be(DemoReadBudget);

    [Theory]
    [InlineData(false, "127.0.0.1", "GET")]
    [InlineData(true, "203.0.113.7", "GET")]
    [InlineData(true, null, "GET")]
    [InlineData(true, "127.0.0.1", "POST")]
    public async Task EveryOtherSessionlessCallerAndEveryWrite_KeepsTheSmallBudget(bool demo, string? address, string method)
        => (await CountAcceptedAsync(SmallBudget + 1, demo, address is null ? null : IPAddress.Parse(address), method))
            .Should().Be(SmallBudget);

    private static async Task<int> CountAcceptedAsync(int requests, bool demo, IPAddress? address, string method)
    {
        var accepted = 0;
        var limiter = new ApiKeyRateLimitMiddleware(_ => { accepted++; return Task.CompletedTask; });
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        for (var index = 0; index < requests; index++)
        {
            var context = new DefaultHttpContext { RequestServices = services };
            context.Response.Body = new MemoryStream();
            context.Request.Path = "/api/workstation/trading";
            context.Request.Method = method;
            context.Connection.RemoteIpAddress = address;
            context.Items[LoginSessionMiddleware.AnonymousPrincipalKey] = true;
            if (demo)
            {
                context.Items[LoginSessionMiddleware.DemoLocalOperatorPrincipalKey] = true;
            }

            await limiter.InvokeAsync(context);
        }

        return accepted;
    }
}
