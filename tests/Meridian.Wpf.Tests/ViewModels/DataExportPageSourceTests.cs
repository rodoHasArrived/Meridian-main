using Meridian.Wpf.Tests.Support;

namespace Meridian.Wpf.Tests.ViewModels;

/// <summary>
/// Page wiring only. Export behaviour is covered on every platform by
/// <c>Meridian.Tests.Ui.DataExportViewModelTests</c>, which compiles the same view model.
/// </summary>
public sealed class DataExportPageSourceTests
{
    [Fact]
    public void Page_BindsTheExportWorkflow()
    {
        var xaml = Read(@"src\Meridian.Wpf\Views\DataExportPage.xaml");

        xaml.Should().Contain("DataExportReadinessCard");
        xaml.Should().Contain("Command=\"{Binding ExportDataCommand}\"");
        xaml.Should().Contain("Command=\"{Binding CancelExportCommand}\"");
        xaml.Should().Contain("ToolTip=\"{Binding ExportReadinessDetail}\"");
        xaml.Should().Contain("ToolTipService.ShowOnDisabled=\"True\"");
        xaml.Should().Contain("ItemsSource=\"{Binding ExportFormatOptions}\"");
        xaml.Should().Contain("{Binding ActionInfoText}");
        xaml.Should().Contain("{Binding DeliveryUnavailableText}");
        xaml.Should().Contain("Command=\"{Binding OpenLeanIntegrationCommand}\"");
    }

    [Fact]
    public void Page_OffersNoControlWithoutAServiceBehindIt()
    {
        var xaml = Read(@"src\Meridian.Wpf\Views\DataExportPage.xaml");
        var codeBehind = Read(@"src\Meridian.Wpf\Views\DataExportPage.xaml.cs");

        foreach (var removed in new[] { "TestDatabaseConnection", "ConfigureDatabaseSync", "TestWebhook", "ConfigureScheduledExport", "ExportToLeanCommand", "SecretInputControl", "SelectedCompression" })
        {
            xaml.Should().NotContain(removed);
            codeBehind.Should().NotContain(removed);
        }

        codeBehind.Should().Contain("AnalysisExportService.Instance.ExportAsync");
    }

    private static string Read(string path) => File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(path));
}
