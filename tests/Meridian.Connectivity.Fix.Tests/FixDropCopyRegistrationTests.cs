using FluentAssertions;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Meridian.Connectivity.Fix.Tests.FixTestMessages;

namespace Meridian.Connectivity.Fix.Tests;

public sealed class FixDropCopyRegistrationTests
{
    [Fact]
    public void Disabled_RegistersNothing()
    {
        var services = new ServiceCollection().AddFixDropCopy(new FixDropCopyOptions());
        services.Should().BeEmpty();
    }

    [Fact]
    public void InvalidConfiguration_RegistersStatusOnly_WithEveryProblemNamed()
    {
        var options = new FixDropCopyOptions { Enabled = true, BeginString = "FIX.4.2", AccountCurrency = "usd" };
        using var provider = new ServiceCollection().AddLogging().AddFixDropCopy(options).BuildServiceProvider();

        provider.GetServices<IBrokerageActivitySync>().Should().BeEmpty();
        var session = provider.GetRequiredService<FixDropCopySession>();
        session.Start().Should().BeFalse();
        var status = session.GetStatus();
        status.State.Should().Be(FixDropCopySessionState.NotConfigured);
        status.ConfigurationErrors.Should().Contain(e => e.Contains("FIX.4.2"))
            .And.Contain(e => e.Contains("AccountCurrency"))
            .And.Contain(e => e.Contains("SenderCompId"))
            .And.Contain(e => e.Contains("StateDirectory"));
    }

    [Fact]
    public async Task ValidConfiguration_ExposesReadOnlyActivitySync_AndHostStartSurvivesUnreachableCounterparty()
    {
        var options = Options(port: 1); // nothing listens on port 1
        options.Password = "s3cret";
        using var provider = new ServiceCollection().AddLogging().AddFixDropCopy(options).BuildServiceProvider();

        var activity = provider.GetServices<IBrokerageActivitySync>().Should().ContainSingle().Subject;
        activity.ProviderId.Should().Be("fix-drop-copy");
        provider.GetServices<IBrokeragePortfolioSync>().Should().BeEmpty("a drop copy carries no balances or positions");

        var hosted = provider.GetServices<IHostedService>().Should().ContainSingle().Subject;
        await hosted.StartAsync(CancellationToken.None);
        try
        {
            var snapshot = await activity.GetActivitySnapshotAsync(Account, null, null, CancellationToken.None);
            snapshot.CashTransactionsSupported.Should().BeFalse();
            snapshot.Fills.Should().BeEmpty();
            var status = provider.GetRequiredService<FixDropCopySession>().GetStatus();
            status.State.Should().NotBe(FixDropCopySessionState.LoggedOn);
            System.Text.Json.JsonSerializer.Serialize(status).Should().NotContain("s3cret");

            await activity.Invoking(a => a.GetActivitySnapshotAsync("ANOTHER", null, null, CancellationToken.None))
                .Should().ThrowAsync<InvalidOperationException>();
        }
        finally
        {
            await hosted.StopAsync(CancellationToken.None);
            await provider.GetRequiredService<FixDropCopySession>().DisposeAsync();
        }
    }

    [Fact]
    public async Task CancelledRequest_IsHonoured()
    {
        await using var session = new FixDropCopySession(Options(), NullLoggerFactory.Instance);
        var source = new FixDropCopyActivitySource(session);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await source.Invoking(s => s.GetActivitySnapshotAsync(Account, null, null, cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }
}
