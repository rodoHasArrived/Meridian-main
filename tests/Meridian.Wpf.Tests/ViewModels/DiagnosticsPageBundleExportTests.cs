using Meridian.Ui.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

/// <summary>
/// The Diagnostics page's Export Diagnostic Bundle action used to report "not yet implemented".
/// It now exports through the shared bundle client and shows what happened at each stage.
/// </summary>
public sealed class DiagnosticsPageBundleExportTests
{
    private const string SaveDirectory = @"C:\bundles";

    [Fact]
    public async Task ExportBundle_SendsTheChosenContentsAndShowsTheSavedBundle()
    {
        DiagnosticBundleRequest? sent = null;
        string? folder = null;
        var receipt = new DiagnosticBundleReceipt
        {
            Success = true,
            BundleId = "diag_20261207_080000_0123456789abcdef012",
            SizeBytes = 2048,
            RedactionApplied = true,
            FilesIncluded = ["manifest.json", "logs/meridian-20261207.log"]
        };
        using var vm = new DiagnosticsPageViewModel(
            exportBundle: (request, directory, _) =>
            {
                sent = request;
                folder = directory;
                return Task.FromResult(DiagnosticBundleExportOutcome.Saved(receipt, Path.Combine(directory, "b.zip"), 2048));
            },
            bundleSaveDirectory: SaveDirectory)
        {
            BundleIncludeEnvironment = false,
            BundleLogDays = 45,
        };

        await vm.ExportBundleAsync();

        sent.Should().Be(new DiagnosticBundleRequest(IncludeEnvironmentVariables: false, LogDays: 30));
        folder.Should().Be(SaveDirectory);
        vm.HasSavedBundle.Should().BeTrue();
        vm.LastSavedBundlePath.Should().Be(Path.Combine(SaveDirectory, "b.zip"));
        vm.DiagnosticOutput.Should().Contain(receipt.BundleId).And.Contain("logs/meridian-20261207.log").And.Contain("applied by host");
        vm.CanExportBundle.Should().BeTrue();
    }

    [Fact]
    public async Task ExportBundle_WhenTheHostRefuses_DoesNotClaimABundleWasSaved()
    {
        using var vm = new DiagnosticsPageViewModel(
            exportBundle: (_, _, _) => Task.FromResult(DiagnosticBundleExportOutcome.Failed(
                DiagnosticBundleExportStage.Generate,
                "The host did not generate a diagnostic bundle: your session does not have the View Diagnostics permission.",
                receipt: null)),
            bundleSaveDirectory: SaveDirectory);

        await vm.ExportBundleAsync();

        vm.HasSavedBundle.Should().BeFalse();
        vm.LastBundleOutcome!.Success.Should().BeFalse();
        vm.BundleExportStatus.Should().Contain("View Diagnostics permission");
        vm.DiagnosticOutput.Should().Contain("Stopped at Generate");
    }

    [Fact]
    public void DiagnosticOutput_StartsWithGuidanceSoTheBoundOutputPanelIsNeverBlank()
    {
        using var vm = new DiagnosticsPageViewModel(bundleSaveDirectory: SaveDirectory);

        vm.DiagnosticOutput.Should().Be("Run a diagnostic check to see output here.");
    }
}
