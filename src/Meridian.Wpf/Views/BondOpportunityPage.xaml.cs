using System.Windows.Controls;
using Meridian.Ui.Services;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels.SecurityMaster;

namespace Meridian.Wpf.Views;

/// <summary>Desktop Accounting → Bond opportunities: price, save and recheck bond screens. Creates no order.</summary>
public partial class BondOpportunityPage : Page
{
    public BondOpportunityPage()
    {
        InitializeComponent();
        var viewModel = new BondOpportunityViewModel(new WorkstationBondOpportunityApiClient(ApiClientService.Instance));
        DataContext = viewModel;
        Unloaded += (_, _) => viewModel.Dispose();
    }
}
