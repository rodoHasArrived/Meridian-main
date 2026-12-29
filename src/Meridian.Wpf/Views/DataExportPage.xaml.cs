using System.Windows.Controls;
using Meridian.Ui.Services.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Views;

/// <summary>
/// Page for exporting recorded market data through the connected host.
/// All behaviour lives in <see cref="DataExportViewModel"/>.
/// </summary>
public partial class DataExportPage : Page
{
    public DataExportPage()
    {
        InitializeComponent();
        DataContext = new DataExportViewModel(
            AnalysisExportService.Instance.ExportAsync,
            tag => Meridian.Wpf.Services.NavigationService.Instance.NavigateTo(tag));
    }
}
