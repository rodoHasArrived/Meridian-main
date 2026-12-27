using System.Windows.Controls;
using Meridian.Ui.Services.Services.Accounting;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.Views;

namespace Meridian.Wpf.Tests.Views;

public sealed partial class IntercompanyNativeControlSmokeTests
{
    [Fact]
    public void AgreementControl_OverviewExpander_LoadsOnExpandAndBindsWithoutErrors()
    {
        WpfTestThread.Run(async () =>
        {
            RunMatUiAutomationFacade.EnsureApplicationResources();
            using var errors = new BindingErrorCapture();
            var client = new AgreementClient();
            using var workspace = new IntercompanyAgreementWorkspace(client) { AsOf = "2026-11-13" };
            await workspace.LoadCommand.ExecuteAsync(null);
            workspace.SelectedRow = Assert.Single(workspace.Agreements);
            await workspace.OpenCommand.ExecuteAsync(null);
            var control = new IntercompanyAgreementsControl { DataContext = workspace };
            var window = Host(control);
            try
            {
                // ArrangeAsync opens every expander, so check the collapsed state after a plain layout pass first.
                window.UpdateLayout();
                var expander = Named<Expander>(control, "Agreement overview");
                Assert.False(expander.IsExpanded);
                Assert.Equal("Expand the overview to load it.", workspace.AgreementOverview.StatusText);

                await ArrangeAsync(window, control);
                Assert.True(expander.IsExpanded);
                Assert.True(workspace.AgreementOverview.IsExpanded); // The two-way binding reaches the workspace.
                for (var i = 0; i < 50 && workspace.AgreementOverview.IsLoading; i++)
                    await Task.Delay(10);
                await ArrangeAsync(window, control);

                // The synthetic client does not serve the overview, so the shared default reports it unavailable.
                Assert.Equal("The agreement overview is unavailable.", workspace.AgreementOverview.StatusText);
                Assert.Empty(Named<DataGrid>(control, "Agreement overview books").Items.Cast<object>());
                Assert.Equal("The agreement overview is unavailable.", Named<TextBlock>(control, "Agreement overview load status").Text);
                Assert.Empty(errors.Messages);
            }
            finally { window.Close(); }
        });
    }
}
