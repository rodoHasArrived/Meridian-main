using FluentAssertions;
using Meridian.Ui.Services.Services;

namespace Meridian.Ui.Tests.Services;

/// <summary>
/// Covers the polling rule behind the order book and live data views, which used to cancel the
/// previous request on every tick and so showed nothing whenever the server was slower than that.
/// </summary>
public sealed class SingleFlightRefreshTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    [Fact]
    public async Task Tick_WhileARefreshIsInFlight_IsSkippedAndTheSlowRefreshStillDelivers()
    {
        var refresh = new SingleFlightRefresh(Generous);
        var response = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = 0;
        var slow = refresh.TryRunAsync(async ct =>
        {
            await response.Task.WaitAsync(ct);
            delivered++;
        });

        for (var tick = 0; tick < 5; tick++)
        {
            (await refresh.TryRunAsync(_ => throw new InvalidOperationException("must not start")))
                .Should().Be(RefreshOutcome.Skipped);
        }

        response.SetResult();

        (await slow).Should().Be(RefreshOutcome.Completed);
        delivered.Should().Be(1);
        (await refresh.TryRunAsync(_ => Task.CompletedTask)).Should().Be(RefreshOutcome.Completed);
    }

    [Fact]
    public async Task Cancel_LetsTheNextSubjectStartAtOnce_AndTheStaleResultIsNotApplied()
    {
        var refresh = new SingleFlightRefresh(Generous);
        var oldResponse = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? shown = null;
        var old = refresh.TryRunAsync(async ct =>
        {
            // This source ignores cancellation, like a response that arrived just before it.
            var value = await oldResponse.Task;
            ct.ThrowIfCancellationRequested();
            shown = value;
        });

        refresh.Cancel();
        (await refresh.TryRunAsync(_ =>
        {
            shown = "MSFT";
            return Task.CompletedTask;
        })).Should().Be(RefreshOutcome.Completed);
        oldResponse.SetResult("SPY");

        (await old).Should().Be(RefreshOutcome.Cancelled);
        shown.Should().Be("MSFT");
    }

    [Fact]
    public async Task StaleRefreshFinishing_DoesNotReleaseTheSlotOfItsSuccessor()
    {
        var refresh = new SingleFlightRefresh(Generous);
        var oldResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = refresh.TryRunAsync(_ => oldResponse.Task);
        refresh.Cancel();
        var successor = refresh.TryRunAsync(_ => newResponse.Task);

        oldResponse.SetResult();
        (await old).Should().Be(RefreshOutcome.Cancelled);

        (await refresh.TryRunAsync(_ => Task.CompletedTask)).Should().Be(RefreshOutcome.Skipped);
        newResponse.SetResult();
        (await successor).Should().Be(RefreshOutcome.Completed);
    }

    [Fact]
    public async Task HungRefresh_TimesOut_AndTheNextTickRuns()
    {
        var refresh = new SingleFlightRefresh(TimeSpan.FromMilliseconds(50));

        (await refresh.TryRunAsync(ct => Task.Delay(Timeout.Infinite, ct)).WaitAsync(TimeSpan.FromSeconds(30)))
            .Should().Be(RefreshOutcome.TimedOut);

        (await refresh.TryRunAsync(_ => Task.CompletedTask)).Should().Be(RefreshOutcome.Completed);
    }

    [Fact]
    public async Task ActivationEnding_IsReportedAsCancelled_NotAsATimeout()
    {
        var refresh = new SingleFlightRefresh(Generous);
        using var activation = new CancellationTokenSource();
        var running = refresh.TryRunAsync(ct => Task.Delay(Timeout.Infinite, ct), activation.Token);

        await activation.CancelAsync();

        (await running).Should().Be(RefreshOutcome.Cancelled);
    }

    [Fact]
    public async Task FailedRefresh_PropagatesAndReleasesTheSlot()
    {
        var refresh = new SingleFlightRefresh(Generous);

        var failing = () => refresh.TryRunAsync(_ => throw new FormatException("bad payload"));

        await failing.Should().ThrowAsync<FormatException>();
        (await refresh.TryRunAsync(_ => Task.CompletedTask)).Should().Be(RefreshOutcome.Completed);
        refresh.Invoking(r => r.Cancel()).Should().NotThrow();
    }
}
