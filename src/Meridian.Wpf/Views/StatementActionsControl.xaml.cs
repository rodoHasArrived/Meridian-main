using Meridian.Wpf.ViewModels;
using Microsoft.Win32;

namespace Meridian.Wpf.Views;

public partial class StatementActionsControl : UserControl
{
    public StatementActionsControl() => InitializeComponent();

    private void ChooseFile(object sender, RoutedEventArgs e)
    {
        if (DataContext is not StatementActionsViewModel actions)
            return;
        var dialog = new OpenFileDialog
        {
            Title = "Choose a broker or custodian statement",
            Filter = "Statements|*.csv;*.txt;*.ofx;*.qfx;*.xml;*.json;*.bai;*.bai2;*.camt;*.053"
        };
        if (dialog.ShowDialog() == true)
            actions.FilePath = dialog.FileName;
    }
}
