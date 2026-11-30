using System.Windows.Controls;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Views;

/// <summary>
/// Batch backtest page code-behind. Provides minimal initialization; all logic is in the ViewModel.
/// </summary>
public partial class BatchBacktestPage : Page
{
    private readonly HashSet<ValidationError> _draftErrors = [];

    private void OnDraftValidationError(object sender, ValidationErrorEventArgs e)
    {
        if (e.Action == ValidationErrorEventAction.Added)
            _draftErrors.Add(e.Error);
        else
            _draftErrors.Remove(e.Error);
        if (DataContext is BatchBacktestViewModel viewModel)
            viewModel.HasDraftInputErrors = _draftErrors.Count > 0;
    }

    public BatchBacktestPage()
    {
        InitializeComponent();
    }

    public BatchBacktestPage(BatchBacktestViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }
}

