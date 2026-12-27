using System.Windows.Controls;
using Meridian.Ui.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Views;

/// <summary>Desktop Portfolio → Whole quantities: size target weights into quantities that cash can pay for. Creates no order.</summary>
public partial class WholeUnitAllocationPage : Page
{
    public WholeUnitAllocationPage()
    {
        InitializeComponent();
        DataContext = new WholeUnitAllocationViewModel(ApiClientService.Instance);
    }
}
