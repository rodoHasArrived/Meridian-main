using Meridian.Wpf.Features.Settings.Shell;
using Meridian.Wpf.Models;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class WorkspaceShellNavigationTests
{
    [Fact]
    public void WorkspaceActions_RemainAvailableWithoutAnAttentionBanner()
    {
        AssertAction(TradingWorkspaceShellPresentationService.BuildCommandGroup(), "Settings");
        var settings = TradingWorkspaceShellPresentationService.CreateActionRequest("Settings");
        settings.UseAppNavigation.Should().BeTrue();
        settings.PageTag.Should().Be("Settings");

        new PortfolioWorkspaceShellViewModel().CockpitDecisionItems.Should()
            .Contain(item => item.PrimaryActionId == "PortfolioImport");
        AssertAction(AccountingWorkspacePresentationService.BuildCommandGroup(hasFund: true), "FundReconciliation");
        AssertAction(ReportingWorkspaceShellPresentationService.BuildCommandGroup(hasFund: true), "FundReportPack");
        AssertAction(StrategyWorkspaceShellPresentationService.BuildCommandGroup(), "StrategyRuns");
        AssertAction(DataWorkspacePresentationBuilder.Build(new DataWorkspaceData()).CommandGroup, "DataQuality");
        AssertAction(new SettingsWorkspaceShellPresentationService().Build(new SettingsWorkspaceShellSnapshot()).CommandGroup, "Settings");
    }

    [Fact]
    public void WorkspaceContext_StillWarnsWhenProviderStatusIsUnavailable()
    {
        var presentation = new SettingsWorkspaceShellPresentationService().Build(new SettingsWorkspaceShellSnapshot
        {
            ProviderCount = 1,
            UnavailableCredentialCount = 1
        });

        presentation.Context.ReviewStateLabel.Should().Be("Credential posture");
        presentation.Context.ReviewStateValue.Should().Be("Status unavailable");
        presentation.Context.ReviewStateTone.Should().Be(WorkspaceTone.Warning);
    }

    private static void AssertAction(WorkspaceCommandGroup group, string pageTag)
        => group.PrimaryCommands.Concat(group.SecondaryCommands)
            .Should().ContainSingle(command => command.Id == pageTag && command.IsEnabled);
}
