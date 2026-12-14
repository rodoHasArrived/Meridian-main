using FluentAssertions;
using Meridian.Core.Config;
using Xunit;

namespace Meridian.Tests.Core.Config;

public sealed class FeatureCapabilityResolverTests
{
    private static readonly FeatureCapabilityDescriptor Required =
        new("desktop.test.required", "Required", "Always on.", DefaultEnabled: true, IsPermanent: true, Workspace: "trading");

    private static readonly FeatureCapabilityDescriptor OptionalOn =
        new("desktop.test.optional", "Optional", "On unless switched off.", DefaultEnabled: true, IsPermanent: false, Workspace: "data");

    private static readonly FeatureCapabilityDescriptor OptionalOff =
        new("desktop.test.preview", "Preview", "Off unless switched on.", DefaultEnabled: false, IsPermanent: false, Workspace: "reporting");

    [Fact]
    public void Resolve_WithoutOverride_UsesTheDeclaredDefault()
    {
        var overrides = FeatureCapabilityResolver.NormalizeOverrides(null);

        var optional = FeatureCapabilityResolver.Resolve(OptionalOn, overrides);
        var preview = FeatureCapabilityResolver.Resolve(OptionalOff, overrides);

        optional.IsEnabled.Should().BeTrue();
        optional.Source.Should().Be(FeatureCapabilityStateSource.Default);
        optional.IsOverridden.Should().BeFalse();
        preview.IsEnabled.Should().BeFalse();
        preview.Source.Should().Be(FeatureCapabilityStateSource.Default);
    }

    [Fact]
    public void Resolve_WithOverride_UsesTheConfiguredValue()
    {
        var overrides = FeatureCapabilityResolver.NormalizeOverrides(new Dictionary<string, bool>
        {
            ["desktop.test.optional"] = false,
            ["desktop.test.preview"] = true
        });

        var optional = FeatureCapabilityResolver.Resolve(OptionalOn, overrides);
        var preview = FeatureCapabilityResolver.Resolve(OptionalOff, overrides);

        optional.IsEnabled.Should().BeFalse();
        optional.Source.Should().Be(FeatureCapabilityStateSource.Override);
        optional.IsOverridden.Should().BeTrue();
        optional.IsOverrideIgnored.Should().BeFalse();
        preview.IsEnabled.Should().BeTrue();
        preview.Source.Should().Be(FeatureCapabilityStateSource.Override);
    }

    [Fact]
    public void Resolve_PermanentCapabilityConfiguredOff_StaysOnAndFlagsTheIgnoredOverride()
    {
        var overrides = FeatureCapabilityResolver.NormalizeOverrides(new Dictionary<string, bool>
        {
            ["desktop.test.required"] = false
        });

        var resolution = FeatureCapabilityResolver.Resolve(Required, overrides);

        resolution.IsEnabled.Should().BeTrue();
        resolution.Source.Should().Be(FeatureCapabilityStateSource.Permanent);
        resolution.IsOverridden.Should().BeTrue();
        resolution.IsOverrideIgnored.Should().BeTrue("a configured 'off' for a permanent capability changes nothing and should be visible as such");
    }

    [Fact]
    public void Resolve_PermanentCapabilityConfiguredOn_IsNotAnIgnoredOverride()
    {
        var overrides = FeatureCapabilityResolver.NormalizeOverrides(new Dictionary<string, bool>
        {
            ["desktop.test.required"] = true
        });

        var resolution = FeatureCapabilityResolver.Resolve(Required, overrides);

        resolution.IsEnabled.Should().BeTrue();
        resolution.IsOverrideIgnored.Should().BeFalse();
    }

    [Fact]
    public void NormalizeOverrides_TrimsKeysDropsBlanksAndKeepsTheFirstOfCaseVariants()
    {
        var overrides = FeatureCapabilityResolver.NormalizeOverrides(
        [
            new KeyValuePair<string, bool>("  desktop.test.optional ", false),
            new KeyValuePair<string, bool>("DESKTOP.TEST.OPTIONAL", true),
            new KeyValuePair<string, bool>("   ", true)
        ]);

        overrides.Should().ContainSingle();
        overrides["desktop.test.optional"].Should().BeFalse();
    }

    [Fact]
    public void IsEnabled_ForAnUndeclaredKey_IsOnOnlyWhenConfigurationTurnsItOn()
    {
        var overrides = FeatureCapabilityResolver.NormalizeOverrides(new Dictionary<string, bool>
        {
            ["desktop.test.unknown-on"] = true,
            ["desktop.test.unknown-off"] = false
        });

        FeatureCapabilityResolver.IsEnabled("desktop.test.unknown-on", null, overrides).Should().BeTrue();
        FeatureCapabilityResolver.IsEnabled("desktop.test.unknown-off", null, overrides).Should().BeFalse();
        FeatureCapabilityResolver.IsEnabled("desktop.test.never-configured", null, overrides).Should().BeFalse();
        FeatureCapabilityResolver.IsEnabled("  ", OptionalOn, overrides).Should().BeFalse();
    }

    [Fact]
    public void FindUnrecognizedOverrides_ReportsOnlyKeysWithNoDeclaredCapability()
    {
        var overrides = FeatureCapabilityResolver.NormalizeOverrides(new Dictionary<string, bool>
        {
            ["DESKTOP.TEST.OPTIONAL"] = false,
            ["desktop.settings.provider-connection-center-inline-management"] = true,
            ["desktop.data.retired-surface"] = false
        });

        var unrecognized = FeatureCapabilityResolver.FindUnrecognizedOverrides([Required, OptionalOn, OptionalOff], overrides);

        unrecognized.Should().Equal(
            new FeatureCapabilityUnrecognizedOverride("desktop.data.retired-surface", false),
            new FeatureCapabilityUnrecognizedOverride("desktop.settings.provider-connection-center-inline-management", true));
    }

    [Fact]
    public void Catalog_DeclaresUniqueKeysEachAssignedToAnOperatorWorkspace()
    {
        string[] operatorWorkspaces = ["trading", "portfolio", "accounting", "reporting", "strategy", "data", "settings"];

        FeatureCapabilityCatalog.All.Select(static capability => capability.CapabilityKey)
            .Should().OnlyHaveUniqueItems(static key => key.ToLowerInvariant());
        FeatureCapabilityCatalog.All.Should().AllSatisfy(capability =>
        {
            capability.Workspace.Should().BeOneOf(operatorWorkspaces, $"{capability.CapabilityKey} must name the workspace it belongs to");
            capability.CapabilityKey.Should().StartWith($"desktop.{capability.Workspace}.");
        });
    }

    [Fact]
    public void Catalog_DeclaresEveryKeyTheBrowserWorkstationGatesOn()
    {
        // The browser Settings provider section hides inline provider controls when this key is
        // off. An undeclared key is never returned by the API, so the gate could not be switched.
        FeatureCapabilityCatalog.All.Should().ContainSingle(capability =>
            capability.CapabilityKey == FeatureCapabilityCatalog.ProviderConnectionCenterInlineManagementKey
            && !capability.IsPermanent
            && capability.DefaultEnabled);
    }

    [Theory]
    [InlineData(FeatureCapabilitySurfaces.None, "changes nothing")]
    [InlineData(FeatureCapabilitySurfaces.BrowserWorkstation, "desktop workstation ignores it")]
    [InlineData(FeatureCapabilitySurfaces.WpfWorkstation, "browser workstation ignores it")]
    public void DescribeEnforcementGap_NamesWhatSwitchingOffWouldNotChange(FeatureCapabilitySurfaces surfaces, string expected)
    {
        var descriptor = OptionalOn with { EnforcedBy = surfaces };

        FeatureCapabilityResolver.DescribeEnforcementGap(descriptor).Should().Contain(expected);
    }

    [Fact]
    public void DescribeEnforcementGap_IsNull_WhenEverySurfaceHonoursTheSwitchOrItCannotBeSwitchedOff()
    {
        FeatureCapabilityResolver.DescribeEnforcementGap(OptionalOn with { EnforcedBy = FeatureCapabilityResolver.AllSurfaces })
            .Should().BeNull();
        FeatureCapabilityResolver.DescribeEnforcementGap(Required)
            .Should().BeNull("a permanent capability cannot be switched off");
    }

    [Fact]
    public void DescribeEnforcingSurfaces_ListsSurfaceNamesInAStableOrder()
    {
        FeatureCapabilityResolver.DescribeEnforcingSurfaces(OptionalOn).Should().BeEmpty();
        FeatureCapabilityResolver.DescribeEnforcingSurfaces(OptionalOn with { EnforcedBy = FeatureCapabilitySurfaces.WpfWorkstation | FeatureCapabilitySurfaces.BrowserWorkstation })
            .Should().Equal("BrowserWorkstation", "WpfWorkstation");
    }

    [Theory]
    [InlineData("TradingHours", FeatureCapabilityCatalog.TradingHoursKey)]
    [InlineData("symbolmapping", FeatureCapabilityCatalog.SecurityMasterKey)]
    [InlineData(" RetentionAssurance ", FeatureCapabilityCatalog.RetentionKey)]
    [InlineData("WorkflowLibrary", FeatureCapabilityCatalog.WorkflowLibraryKey)]
    public void FindByDesktopPage_ReturnsTheSwitchThatHidesThePage(string pageTag, string expectedKey)
    {
        FeatureCapabilityCatalog.FindByDesktopPage(pageTag)!.CapabilityKey.Should().Be(expectedKey);
    }

    [Theory]
    [InlineData("TradingShell")]
    [InlineData("")]
    [InlineData(null)]
    public void FindByDesktopPage_ReturnsNull_ForPagesNoSwitchControls(string? pageTag)
    {
        FeatureCapabilityCatalog.FindByDesktopPage(pageTag).Should().BeNull();
    }
}
