using Meridian.Contracts.Workstation;
using Meridian.Ui.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

/// <summary>
/// The desktop reads the investigations the browser workstation keeps on the host. A failed or
/// unsupported read is stated, never shown as "no investigations", and the page stays read-only.
/// </summary>
public sealed class InvestigationsViewModelTests
{
    private static readonly DateTimeOffset Added = new(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ApplyList_ShouldSayWhenTheHostDoesNotKeepInvestigations()
    {
        var viewModel = new InvestigationsViewModel(ApiClientService.Instance, _ => { });

        viewModel.ApplyList(null, 501);

        viewModel.StatusText.Should().Contain("does not keep investigations");
        viewModel.Investigations.Should().BeEmpty();
        viewModel.Rows.Should().BeEmpty();
    }

    [Fact]
    public void ApplyList_ShouldSelectTheFirstInvestigationAndListItsPagesAsNotYetChecked()
    {
        var viewModel = new InvestigationsViewModel(ApiClientService.Instance, _ => { });
        var investigation = new InvestigationDto("inv-1", "Why is brk-1 open?", "Provider B was late.", 3, Added, Added,
            [new InvestigationPageDto("/trading", "Trading", Added)]);

        viewModel.ApplyList([investigation], 200);

        viewModel.SelectedInvestigation.Should().Be(investigation);
        viewModel.Notes.Should().Be("Provider B was late.");
        viewModel.Rows.Should().ContainSingle().Which.Route.Should().Be("/trading");
        viewModel.StatusText.Should().Contain("never a record");
    }
}
