using FluentAssertions;
using Meridian.Execution;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>The hosted workstation reads the order manager's options from its configuration section.</summary>
public sealed class UiServerOrderManagementOptionsTests
{
    [Fact]
    public void IntentNetting_ConfiguredInTheOrderManagementSection_ReachesTheHostedOrderManager()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{OrderManagementSystemOptions.SectionKey}:MaxRetainedOrders"] = "321",
            [$"{OrderManagementSystemOptions.SectionKey}:IntentNetting:Enabled"] = "true",
            [$"{OrderManagementSystemOptions.SectionKey}:IntentNetting:Window"] = "00:00:01",
            [$"{OrderManagementSystemOptions.SectionKey}:IntentNetting:MaxCombinedQuantity"] = "5000"
        }).Build();

        var options = UiServer.ComposeOrderManagementOptions(configuration, requireProductionSafetyDependencies: true);

        options.MaxRetainedOrders.Should().Be(321);
        options.RequireProductionSafetyDependencies.Should().BeTrue();
        options.IntentNetting.Enabled.Should().BeTrue();
        options.IntentNetting.ValidatedWindow.Should().Be(TimeSpan.FromSeconds(1));
        options.IntentNetting.MaxCombinedQuantity.Should().Be(5000m);
    }

    [Fact]
    public void IntentNetting_StaysOff_WhenNotConfigured()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{OrderManagementSystemOptions.SectionKey}:RequireProductionSafetyDependencies"] = "false"
        }).Build();

        var options = UiServer.ComposeOrderManagementOptions(configuration, requireProductionSafetyDependencies: true);

        options.IntentNetting.Enabled.Should().BeFalse();
        options.RequireProductionSafetyDependencies.Should().BeTrue("production safety comes from the composition, not configuration");
    }
}
