using FluentAssertions;
using Meridian.Storage.Operations;
using Meridian.Strategies.Models;
using Meridian.Strategies.Storage;
using Xunit;

namespace Meridian.Tests.Strategies;

public sealed class PaperFillPricingTests
{
    [Fact]
    public void PaperRun_ReadsBackWhatItsActivationRecorded()
    {
        var run = StrategyRunEntry.Start("s1", "Strategy One", RunType.Paper);

        run.ReadPaperFillPricing().Should().BeNull("nothing is recorded until an activation says how fills are priced");
        run.WithPaperFillPricing(PaperFillPricing.InProcess(TimeSpan.FromSeconds(4.2))).ReadPaperFillPricing()
            .Should().Be(new PaperFillPricing(PaperFillPricingSources.InProcess, 5), "a fractional window rounds up");
        run.WithPaperFillPricing(PaperFillPricing.InProcess(null)).ReadPaperFillPricing()!.IsUnbounded.Should().BeTrue();
        run.WithPaperFillPricing(PaperFillPricing.BrokerPaper).ReadPaperFillPricing().Should().Be(PaperFillPricing.BrokerPaper);
    }

    [Fact]
    public void LaterActivations_KeepTheWeakestPricingTheRunEverHad()
    {
        var run = StrategyRunEntry.Start("s1", "Strategy One", RunType.Paper)
            .WithPaperFillPricing(PaperFillPricing.InProcess(TimeSpan.FromSeconds(10)));

        run.WithPaperFillPricing(PaperFillPricing.InProcess(TimeSpan.FromSeconds(60))).ReadPaperFillPricing()!
            .MaxObservationAgeSeconds.Should().Be(60, "the widest window applied to some of the fills");
        run.WithPaperFillPricing(PaperFillPricing.InProcess(null)).ReadPaperFillPricing()!.IsUnbounded.Should().BeTrue();
        run.WithPaperFillPricing(PaperFillPricing.InProcess(null))
            .WithPaperFillPricing(PaperFillPricing.InProcess(TimeSpan.FromSeconds(5)))
            .ReadPaperFillPricing()!.IsUnbounded.Should().BeTrue("a recovery under a window cannot clear an unbounded activation");
        run.WithPaperFillPricing(PaperFillPricing.BrokerPaper).ReadPaperFillPricing()!
            .MaxObservationAgeSeconds.Should().Be(10, "broker fills add no in-process window");
    }

    [Fact]
    public void LaterActivations_KeepThatScaffoldFillsWereEverAllowed()
    {
        var window = TimeSpan.FromSeconds(10);
        var run = StrategyRunEntry.Start("s1", "Strategy One", RunType.Paper);
        var scaffold = PaperFillPricing.InProcess(window, allowedScaffoldFills: true);

        run.WithPaperFillPricing(scaffold).WithPaperFillPricing(PaperFillPricing.InProcess(window)).ReadPaperFillPricing()
            .Should().Be(scaffold, "turning the setting off cannot clear fills already made");
        run.WithPaperFillPricing(PaperFillPricing.InProcess(window)).WithPaperFillPricing(scaffold).ReadPaperFillPricing()
            .Should().Be(scaffold);
        run.WithPaperFillPricing(scaffold).WithPaperFillPricing(PaperFillPricing.InProcess(null)).ReadPaperFillPricing()
            .Should().Be(PaperFillPricing.InProcess(null, true));
        run.WithPaperFillPricing(scaffold).WithPaperFillPricing(PaperFillPricing.BrokerPaper).ReadPaperFillPricing()
            .Should().Be(scaffold);
    }

    [Fact]
    public void RunActiveBeforeWithoutARecord_StaysUnrecorded()
    {
        var windowed = PaperFillPricing.InProcess(TimeSpan.FromSeconds(10));
        var run = StrategyRunEntry.Start("s1", "Strategy One", RunType.Paper);

        foreach (var active in new[]
                 {
                     run.Activated(), run.Activated().Suspended(), run.Activated().Paused(),
                     run.Activated().RequestStart(),
                     // A deferral retained before deferrals kept whether the run was ever active.
                     run.Activated().Suspended().ActivationDeferred("Disabled."),
                     run with { PaperFillPricing = new(PaperFillPricingSources.InProcess, -3) }
                 })
        {
            var recovered = active.WithPaperFillPricing(windowed);
            recovered.ReadPaperFillPricing().Should().BeNull("{0} may follow fills nothing explains", active.LastLifecycleEvent);
            recovered.WithPaperFillPricing(windowed).ReadPaperFillPricing().Should().BeNull("a later activation cannot explain them either");
        }

        run.WithPaperFillPricing(windowed).WithPaperFillPricing(null).ReadPaperFillPricing()
            .Should().BeNull("one activation the host could not describe leaves the run unexplained");
    }

    [Fact]
    public async Task RecordedPricing_SurvivesTheDurableRunHistory()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            var run = StrategyRunEntry.Start("s1", "Strategy One", RunType.Paper)
                .WithPaperFillPricing(PaperFillPricing.InProcess(TimeSpan.FromSeconds(15), allowedScaffoldFills: true));
            await new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot)).RecordRunAsync(run);

            var reloaded = await new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot)).GetRunByIdAsync(run.RunId);

            reloaded!.ReadPaperFillPricing().Should().Be(new PaperFillPricing(PaperFillPricingSources.InProcess, 15, true));
        }
        finally
        {
            if (Directory.Exists(dataRoot))
                Directory.Delete(dataRoot, recursive: true);
        }
    }

    [Fact]
    public void NonPaperRun_IsUnchanged()
    {
        var run = StrategyRunEntry.Start("s1", "Strategy One", RunType.Live);

        run.WithPaperFillPricing(PaperFillPricing.InProcess(null)).Should().BeSameAs(run);
    }

    [Fact]
    public void UnreadableRecord_ReadsAsUnrecorded()
    {
        var run = StrategyRunEntry.Start("s1", "Strategy One", RunType.Paper);

        (run with { PaperFillPricing = new(PaperFillPricingSources.InProcess, -3) }).ReadPaperFillPricing().Should().BeNull();
        (run with { PaperFillPricing = new("someone-else", null) }).ReadPaperFillPricing().Should().BeNull();
    }
}
