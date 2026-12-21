using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.ViewModels;
using Meridian.Wpf.Views;

namespace Meridian.Wpf.Tests.Views;

public sealed class DataQualityPageSmokeTests
{
    [Fact]
    public void DataQualityPageSource_ShouldWireSymbolSearchRecovery()
    {
        var xaml = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(@"src\Meridian.Wpf\Views\DataQualityPage.xaml"));
        var code = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(@"src\Meridian.Wpf\Views\DataQualityPage.xaml.cs"));

        xaml.Should().Contain("DataQualityFreshnessStrip");
        xaml.Should().Contain("Text=\"{Binding LastUpdateText}\"");
        xaml.Should().Contain("WorkspaceCommandBarControl");
        xaml.Should().NotContain("EmbeddedShellHeroCardStyle");
        xaml.Should().NotContain("Click=\"Refresh_Click\"");
        xaml.Should().NotContain("Click=\"RunQualityCheck_Click\"");
        xaml.Should().Contain("Text=\"{Binding SymbolFilterScopeText}\"");
        xaml.Should().Contain("workstation:DenseDataGridControl");
        xaml.Should().Contain("Table=\"{Binding SymbolQualityTable}\"");
        xaml.Should().Contain("SelectedItem=\"{Binding SelectedSymbolQuality, Mode=TwoWay}\"");
        xaml.Should().Contain("GridAutomationId=\"DataQualitySymbolQualityGrid\"");
        xaml.Should().Contain("AutomationProperties.AutomationId=\"DataQualityCompareSelectedSymbolButton\"");
        xaml.Should().Contain("IsEnabled=\"{Binding CanCompareSelectedSymbol}\"");
        xaml.Should().Contain("Text=\"{Binding SymbolEmptyStateTitle}\"");
        xaml.Should().Contain("Text=\"{Binding SymbolEmptyStateDetail}\"");
        xaml.Should().Contain("AutomationProperties.AutomationId=\"DataQualityClearSymbolFilterButton\"");
        xaml.Should().Contain("SelectedItem=\"{Binding SelectedAlert, Mode=TwoWay}\"");
        xaml.Should().Contain("Content=\"{Binding AcknowledgeVisibleText}\"");
        xaml.Should().Contain("Text=\"{Binding AlertScopeText}\"");
        xaml.Should().Contain("IsEnabled=\"{Binding CanAcknowledgeAlerts}\"");
        xaml.Should().Contain("Text=\"{Binding AcknowledgementStatus}\"");
        xaml.Should().Contain("Text=\"{Binding GapScopeText}\"");
        xaml.Should().Contain("Text=\"{Binding GapRepairStatus}\"");
        xaml.Should().Contain("Text=\"{Binding DisabledReason}\"");
        xaml.Should().Contain("Click=\"StopGapRepairs_Click\"");
        xaml.Should().NotContain("No data gaps detected.");
        xaml.Should().Contain("Click=\"StopAcknowledgement_Click\"");
        xaml.Should().Contain("Text=\"{Binding Severity}\"");
        xaml.Should().NotContain("Content=\"Acknowledge All\"");
        code.Should().NotContain("Refresh_Click");
        code.Should().NotContain("RunQualityCheck_Click");
        code.Should().Contain("ClearSymbolFilter_Click");
        code.Should().Contain("_viewModel.ClearSymbolFilter()");
        code.Should().Contain("CompareSelectedProvider_Click");
        code.Should().Contain("_viewModel.SelectedSymbolQuality");
        code.Should().Contain("_viewModel.CancelAcknowledgement()");
    }

    [Fact]
    public void DataQualityPage_ShouldResolveWithApplicationResources()
    {
        WpfTestThread.Run(() =>
        {
            RunMatUiAutomationFacade.EnsureApplicationResources();

            var services = new ServiceCollection();
            var configureServices = typeof(Meridian.Wpf.App)
                .GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static);

            configureServices.Should().NotBeNull();
            AppServiceTestHost.InvokeConfigureServices(configureServices!, services);

            using var serviceProvider = services.BuildServiceProvider();

            var exception = Record.Exception(() =>
            {
                var page = serviceProvider.GetRequiredService<DataQualityPage>();

                page.DataContext.Should().BeOfType<DataQualityViewModel>();
            });

            exception.Should().BeNull();
        });
    }
}
