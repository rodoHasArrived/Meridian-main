using Meridian.Contracts.Api;
using Meridian.Contracts.Backfill;
using Meridian.Ui.Services;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class BackfillRecoveryPresentationTests
{
    [Fact]
    public void ProviderChoices_UseTheHostIntervalsAndExcludeAmbiguousOrUnavailableSources()
    {
        var choices = BackfillViewModel.ProviderChoices(
        [
            new() { Name = "venue", DisplayName = "Vendor", SupportedGranularities = ["Daily", "5Min", "daily", ""] },
            new() { Name = "hidden", IsAvailable = false },
            new() { Name = "repeat" },
            new() { Name = "REPEAT" },
            new() { Name = " invalid" },
            new() { Name = "" }
        ]);

        var choice = choices.Should().ContainSingle().Which;
        choice.Label.Should().Be("Vendor (venue)");
        choice.Intervals.Should().Equal("Daily", "5Min");
        choice.Supports("5min").Should().BeTrue();
        choice.Supports("Hourly").Should().BeFalse();
        choice.Guidance.Should().Contain("daily").And.Contain("5-minute");
    }

    [Fact]
    public void ProviderChoices_OlderHostsWithoutIntervalsRequireExplicitGuidance()
    {
        var choice = BackfillViewModel.ProviderChoices([new() { Name = "legacy" }]).Single();
        choice.Label.Should().Be("legacy");
        choice.Guidance.Should().Contain("Intervals unavailable");
        choice.Supports("Daily").Should().BeTrue();
    }

    [Fact]
    public void ConfiguredSymbols_DoNotFlattenContractsOrSilentlyImportOnlyPartOfTheConfiguration()
    {
        BackfillViewModel.UnqualifiedSymbols([new() { Symbol = "ABC" }, new() { Symbol = " DEF " }])
            .Should().Equal("ABC", "DEF");
        BackfillViewModel.UnqualifiedSymbols(
        [
            new() { Symbol = "DEF" },
            new() { Symbol = "ABC", SecurityType = "OPT", Strike = 50, Right = "C" },
            new() { Symbol = "ABC", SecurityType = "OPT", Strike = 60, Right = "C" }
        ]).Should().BeEmpty();
        BackfillViewModel.UnqualifiedSymbols([new() { Symbol = "ABC", PrimaryExchange = "XNYS" }]).Should().BeEmpty();
        BackfillViewModel.UnqualifiedSymbols([new() { Symbol = "ABC", Currency = "CAD" }]).Should().BeEmpty();
        BackfillViewModel.UnqualifiedSymbols([new() { Symbol = "ABC" }, new() { Symbol = "abc" }]).Should().BeEmpty();
    }

    [Fact]
    public void ConfiguredSymbols_KeepTypedSymbolsAndNeverSubstituteExamplesForAnEmptyRead()
    {
        BackfillViewModel.AppendSymbols("MySymbol", []).Should().Be("MySymbol");
        BackfillViewModel.AppendSymbols(null, []).Should().BeEmpty();
        BackfillViewModel.AppendSymbols("abc, XYZ", "xyz", "new").Should().Be("ABC, XYZ, NEW");
    }

    [Fact]
    public void BackfillPage_ProvidesHostChoicesAndKeepsTheRequestModeVisible()
    {
        var xaml = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(@"src\Meridian.Wpf\Views\BackfillPage.xaml"));
        xaml.Should().Contain("ItemsSource=\"{Binding Providers}\"")
            .And.Contain("SelectedItem=\"{Binding SelectedProvider, Mode=TwoWay}\"")
            .And.Contain("IsChecked=\"{Binding ResumeFromRetainedCoverage}\"")
            .And.Contain("Click=\"PreviewRequest_Click\"")
            .And.Contain("Click=\"ViewSchedules_Click\"")
            .And.Contain("Add configured symbols")
            .And.Contain("Check session gaps before using these bars")
            .And.Contain("Content=\"Stop waiting\"")
            .And.Contain("Content=\"Hide until refresh\"")
            .And.NotContain("Open guided backfill setup");
    }

    [Fact]
    public void BackfillCancellation_ButtonAndPaletteShareOneLocalConfirmation()
    {
        var code = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(@"src\Meridian.Wpf\Views\BackfillPage.xaml.cs"));
        var model = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(@"src\Meridian.Wpf\ViewModels\BackfillViewModel.cs"));

        code.Should().Contain("_viewModel.ConfirmStopWaiting = ConfirmStopWaiting");
        code.Should().Contain("MessageBoxResult.No");
        code.Should().Contain("=> _viewModel.CancelBackfill()");
        model.Should().Contain("new RelayCommand(CancelBackfill)");
        model.Should().Contain("ConfirmStopWaiting?.Invoke() != true");
        model.Should().Contain("attempt != _localAttempt");
        model.Should().NotContain("_navigationService.NavigateTo(\"Backfill\")");
    }

    [Fact]
    public void RecoveryRow_PreservesScopeAndExplainsLegacyJobs()
    {
        var job = new BackfillCheckpoint
        {
            JobId = "local",
            Provider = "example",
            FromDate = new DateTime(2026, 2, 2),
            ToDate = new DateTime(2026, 2, 3),
            CreatedAt = DateTime.UtcNow,
            SymbolCheckpoints =
            [
                new() { Symbol = "A", Status = SymbolCheckpointStatus.Completed },
                new() { Symbol = "B", Status = SymbolCheckpointStatus.Skipped },
                new() { Symbol = "C", Status = SymbolCheckpointStatus.Downloading },
                new() { Symbol = "D", Status = SymbolCheckpointStatus.Failed }
            ]
        };
        var old = BackfillViewModel.BuildRecoveryRow(job, "host");
        old.CanResume.Should().BeFalse();
        old.ResumeBlockReason.Should().Contain("interval");
        old.RemainingSymbols.Should().Be("C, D");
        old.SymbolsSummary.Should().Contain("2 of 4 processed");
        old.Interval.Should().NotContain("daily");

        job.RequestVersion = 1;
        job.Granularity = "5Min";
        job.HostKey = "host";
        BackfillViewModel.BuildRecoveryRow(job, "other").CanResume.Should().BeFalse();
        var row = BackfillViewModel.BuildRecoveryRow(job, "host");
        row.CanResume.Should().BeTrue();
        row.DateRange.Should().Be("2026-02-02 — 2026-02-03");
        row.ResumeLabel.Should().Contain("example").And.Contain("5-minute").And.Contain("2 symbols");
    }

    [Theory]
    [InlineData(SymbolBackfillStatus.Skipped, 0, null, "0 fetched", "100%", "Skipped by host")]
    [InlineData(SymbolBackfillStatus.Completed, 17, null, "17 retained", "100%", "Completed")]
    [InlineData(SymbolBackfillStatus.Pending, 0, "Incomplete", "—", "—", "Needs review")]
    [InlineData(SymbolBackfillStatus.Failed, 0, "Unavailable", "—", "—", "Failed")]
    public void ResultRows_KeepUnknownNewCountsSeparateFromCoveredSymbols(
        string status, int bars, string? error, string barsText, string progress, string label)
    {
        var row = BackfillViewModel.BuildRequestRow(new SymbolBackfillProgress
        {
            Symbol = "AAA",
            Status = status,
            BarsDownloaded = bars,
            ErrorMessage = error
        }, "range", "sample");
        row.Symbol.Should().Be("AAA");
        row.BarsText.Should().Be(barsText);
        row.ProgressText.Should().Be(progress);
        row.StatusText.Should().Be(label);
        row.ErrorText.Should().Be(error ?? "");
        row.CurrentProvider.Should().Be("sample");
    }
}
