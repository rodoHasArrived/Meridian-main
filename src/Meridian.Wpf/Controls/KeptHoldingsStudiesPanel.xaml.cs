using System.Windows.Controls;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Controls;

/// <summary>
/// Keeps, lists, opens, compares and deletes holdings studies. Bind its <c>DataContext</c> to a
/// <see cref="KeptHoldingsStudiesViewModel{TRequest, TResult}"/>. The list is read once the panel is on screen.
/// </summary>
public partial class KeptHoldingsStudiesPanel : UserControl
{
    public KeptHoldingsStudiesPanel()
    {
        InitializeComponent();
        // The page sets its data after it loads, so either can come last.
        Loaded += (_, _) => TellShown();
        DataContextChanged += (_, _) => TellShown();
    }

    private void TellShown()
    {
        if (IsLoaded)
            (DataContext as IKeptHoldingsStudies)?.OnShown();
    }
}
