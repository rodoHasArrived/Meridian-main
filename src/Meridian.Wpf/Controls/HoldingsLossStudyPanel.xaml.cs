using System.Windows.Controls;

namespace Meridian.Wpf.Controls;

/// <summary>
/// Inputs and results of the holdings loss study. Bind its <c>DataContext</c> to a
/// <see cref="ViewModels.HoldingsLossStudyViewModel"/>.
/// </summary>
public partial class HoldingsLossStudyPanel : UserControl
{
    public HoldingsLossStudyPanel()
    {
        InitializeComponent();
    }
}
