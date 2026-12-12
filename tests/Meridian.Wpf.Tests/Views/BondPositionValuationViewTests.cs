#if WINDOWS
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Meridian.Contracts.Api;
using Meridian.Contracts.AssetOperations;
using Meridian.Ui.Services;
using Meridian.Wpf.Services;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.Tests.ViewModels;
using Meridian.Wpf.ViewModels.SecurityMaster;
using Meridian.Wpf.Views;

namespace Meridian.Wpf.Tests.Views;

[Collection("NavigationServiceSerialCollection")]
public sealed class BondPositionValuationViewTests
{
    [Fact]
    public void Controls_SelectExactPositionAndSettlement_ThenDisplaySharedReadModelWithoutPrincipalOnlyPnl()
    {
        WpfTestThread.Run(async () =>
        {
            var client = Substitute.For<IWorkstationSecurityMasterApiClient>();
            client.GetAssetOperationsAsync(BondPositionValuationFixture.SecurityId, Arg.Any<CancellationToken>())
                .Returns(ApiResponse<AssetOperationsDetailDto>.Ok(BondPositionValuationFixture.Operations()));
            client.GetAssetMarketValuationAsync(Arg.Any<AssetPositionMarketValuationRequest>(), Arg.Any<CancellationToken>())
                .Returns(ApiResponse<AssetPositionMarketValuationDto>.Ok(BondPositionValuationFixture.Result()));
            using var model = new BondPositionValuationViewModel(client, BondPositionValuationFixture.SecurityId);
            var control = new BondPositionValuationView { DataContext = model };
            var window = new Window { Width = 1100, Height = 850, Content = control };
            try
            {
                window.Show(); window.UpdateLayout();
                await model.RefreshPositionsCommand.ExecuteAsync(null);
                var position = Named<ComboBox>(control, "Valuation book position");
                position.SelectedIndex = 0;
                Named<DatePicker>(control, "Valuation settlement date").SelectedDate = new DateTime(2026, 4, 1);
                await model.CalculateCommand.ExecuteAsync(null);
                window.UpdateLayout();
                var metrics = Named<ItemsControl>(control, "Bond position valuation metrics");
                metrics.Items.Cast<BondMetricRow>().Should().Contain(row => row.Label == "Market-over-book difference · USD" && row.Value == "10000.00");
                metrics.Items.Cast<BondMetricRow>().Should().NotContain(row => row.Value == "25000.00");
                PresentationSource.FromVisual(metrics).Should().NotBeNull();
                Descendants<Button>(control).Single(button => Equals(button.Content, "Retain calculation")).IsEnabled.Should().BeTrue();
            }
            finally { window.Close(); }
        });
    }

    private static T Named<T>(DependencyObject root, string name) where T : DependencyObject
        => Descendants<T>(root).Single(control => AutomationProperties.GetName(control) == name);
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T item) yield return item;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }
}
#endif
