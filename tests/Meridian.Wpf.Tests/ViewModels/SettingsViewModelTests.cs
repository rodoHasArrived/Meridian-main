using System.Globalization;
using Meridian.Contracts.Configuration;
using Meridian.Wpf.Services;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.ViewModels;
using CredentialState = Meridian.Ui.Services.Services.CredentialState;
using ProviderCredentialStatus = Meridian.Ui.Services.Services.ProviderCredentialStatus;
using SimpleStatus = Meridian.Ui.Services.Services.SimpleStatus;
using StatusProviderInfo = Meridian.Ui.Services.Services.StatusProviderInfo;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class SettingsViewModelTests
{
    [Fact]
    public void AppVersionText_ReportsRealAssemblyVersion()
    {
        WpfTestThread.Run(() =>
        {
            var viewModel = CreateViewModel();
            var expected = typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

            DiagnosticsPageViewModel.AppVersion.Should().Be(expected);
            viewModel.AppVersionText.Should().Be($"Version {expected}");
        });
    }

    [Fact]
    public void RecentActivity_IsEmpty_WithNoFabricatedEntries()
    {
        WpfTestThread.Run(() =>
        {
            var viewModel = CreateViewModel();

            viewModel.RecentActivity.Should().BeEmpty();
        });
    }

    [Fact]
    public void SettingsSurfaces_DisplayAssemblyVersionWithoutFabricatedContent()
    {
        var viewModelSource = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(@"src\Meridian.Wpf\ViewModels\SettingsViewModel.cs"));
        var settingsXaml = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(@"src\Meridian.Wpf\Views\SettingsPage.xaml"));
        var diagnosticsXaml = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(@"src\Meridian.Wpf\Views\DiagnosticsPage.xaml"));
        var diagnosticsViewModelSource = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(@"src\Meridian.Wpf\ViewModels\DiagnosticsPageViewModel.cs"));

        viewModelSource.Should().NotContain("1.6.1");
        viewModelSource.Should().NotContain("You are running the latest version");
        viewModelSource.Should().NotContain("Cloud sync");
        settingsXaml.Should().NotContain("1.6.1");
        settingsXaml.Should().Contain("{Binding AppVersionText}");
        diagnosticsXaml.Should().NotContain("1.6.1");
        diagnosticsXaml.Should().Contain("x:Name=\"AppVersionText\"");
        diagnosticsViewModelSource.Should().NotContain("1.6.1");
        diagnosticsViewModelSource.Should().Contain("Assembly.GetName().Version");
    }

    [Fact]
    public void SettingsSurfaces_DoNotClaimProfileApplicationOrInventCredentialTestTimes()
    {
        var viewModelSource = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(@"src\Meridian.Wpf\ViewModels\SettingsViewModel.cs"));
        var settingsXaml = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(@"src\Meridian.Wpf\Views\SettingsPage.xaml"));

        viewModelSource.Should().NotContain("Last tested");
        viewModelSource.Should().NotContain("profile: {profile.Description}");
        viewModelSource.Should().NotContain("SelectProfileCommand");
        settingsXaml.Should().NotContain("SelectProfileCommand");
        settingsXaml.Should().NotContain("{Binding StoredCredentials}");
        settingsXaml.Should().Contain("{Binding ManageCredentialsCommand}");
    }

    [Fact]
    public void DescribeCredentialStatus_UsesRealVerificationOutcome()
    {
        var verifiedAt = new DateTimeOffset(2026, 11, 28, 16, 2, 0, TimeSpan.Zero);
        var verified = Status("alpaca", CredentialState.Configured, ProviderVerificationStateDto.Verified, verifiedAt);
        var failed = Status("polygon", CredentialState.Configured, ProviderVerificationStateDto.Failed, verifiedAt);
        var untested = Status("tiingo", CredentialState.Configured, ProviderVerificationStateDto.NotVerified, null);
        var unavailable = Status("nasdaq", CredentialState.Unavailable, ProviderVerificationStateDto.NotVerified, null);

        SettingsViewModel.DescribeCredentialStatus(verified).Should().StartWith("Stored • Verified ");
        SettingsViewModel.DescribeCredentialStatus(failed).Should().StartWith("Stored • Last test failed ");
        SettingsViewModel.DescribeCredentialStatus(untested).Should().Be("Stored • Not tested yet");
        SettingsViewModel.DescribeCredentialStatus(unavailable).Should().Be("Stored");
    }

    [Fact]
    public void SummarizeCredentialStatuses_CountsOnlyConfiguredRequiredProviders()
    {
        var verifiedAt = new DateTimeOffset(2026, 11, 28, 16, 2, 0, TimeSpan.Zero);
        var summary = SettingsViewModel.SummarizeCredentialStatuses(
        [
            Status("alpaca", CredentialState.Configured, ProviderVerificationStateDto.Verified, verifiedAt),
            Status("polygon", CredentialState.Missing, ProviderVerificationStateDto.NotVerified, null),
            Status("stooq", CredentialState.NotRequired, ProviderVerificationStateDto.NotRequired, null),
            Status("nasdaq", CredentialState.Unavailable, ProviderVerificationStateDto.NotVerified, null),
        ]);

        summary.Text.Should().Be("1 of 2 configured");
        summary.Tone.Should().Be(SettingsViewModel.CredentialSummaryTone.Attention);
        summary.LastVerifiedAt.Should().Be(verifiedAt);
    }

    [Fact]
    public void SummarizeCredentialStatuses_ReportsUnavailableWhenServiceCannotAnswer()
    {
        var summary = SettingsViewModel.SummarizeCredentialStatuses(
        [
            Status("alpaca", CredentialState.Unavailable, ProviderVerificationStateDto.NotVerified, null),
        ]);

        summary.Text.Should().Be("Unavailable");
        summary.Tone.Should().Be(SettingsViewModel.CredentialSummaryTone.Unknown);
        summary.LastVerifiedAt.Should().BeNull();
    }

    [Fact]
    public void SystemStatus_DoesNotHardCodeCollectorOrSyncTime()
    {
        var viewModelSource = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(@"src\Meridian.Wpf\ViewModels\SettingsViewModel.cs"));

        viewModelSource.Should().NotContain("\"2 min ago\"");
        viewModelSource.Should().NotContain("CollectorStatusText = \"Running\"");
    }

    [Fact]
    public void DescribeCollectorStatus_UnreachableHost_IsNeverReportedAsRunning()
    {
        var description = SettingsViewModel.DescribeCollectorStatus(null);

        description.CollectorText.Should().Be("Host unreachable");
        description.Tone.Should().Be(SettingsViewModel.SystemStatusTone.Failed);
        description.LastSyncText.Should().Be("Unknown");
    }

    [Fact]
    public void DescribeCollectorStatus_ConnectedProvider_ReportsProviderAndLastMessageTime()
    {
        var receivedAt = new DateTimeOffset(2026, 11, 30, 18, 5, 0, TimeSpan.Zero);
        var description = SettingsViewModel.DescribeCollectorStatus(new SimpleStatus
        {
            Provider = new StatusProviderInfo { ActiveProvider = "Alpaca", IsConnected = true, LastMessageReceivedAt = receivedAt }
        });

        description.CollectorText.Should().Be("Running · Alpaca");
        description.Tone.Should().Be(SettingsViewModel.SystemStatusTone.Healthy);
        description.LastSyncText.Should().Be(receivedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));
    }

    [Fact]
    public void DescribeCollectorStatus_DisconnectedOrReconnecting_NeedsAttentionAndNeverInventsASyncTime()
    {
        var disconnected = SettingsViewModel.DescribeCollectorStatus(new SimpleStatus
        {
            Provider = new StatusProviderInfo { ActiveProvider = "Polygon", IsConnected = false }
        });
        var reconnecting = SettingsViewModel.DescribeCollectorStatus(new SimpleStatus
        {
            Provider = new StatusProviderInfo { IsConnected = false, IsReconnecting = true }
        });
        var noProvider = SettingsViewModel.DescribeCollectorStatus(new SimpleStatus());

        disconnected.CollectorText.Should().Be("Disconnected · Polygon");
        disconnected.Tone.Should().Be(SettingsViewModel.SystemStatusTone.Attention);
        disconnected.LastSyncText.Should().Be("Not reported");
        reconnecting.CollectorText.Should().Be("Reconnecting");
        noProvider.CollectorText.Should().Be("Provider status unavailable");
        noProvider.Tone.Should().Be(SettingsViewModel.SystemStatusTone.Unknown);
    }

    private static ProviderCredentialStatus Status(
        string providerId,
        CredentialState state,
        ProviderVerificationStateDto verification,
        DateTimeOffset? lastVerifiedAt)
        => new(providerId, providerId, state, "Stored", [], VerificationState: verification, LastVerifiedAt: lastVerifiedAt);

    private static SettingsViewModel CreateViewModel()
        => new(
            ConfigService.Instance,
            NotificationService.Instance,
            StatusService.Instance);
}
