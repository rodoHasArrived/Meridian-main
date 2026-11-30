using System.Text.Json;
using FluentAssertions;
using Meridian.Application.UI;
using Meridian.Contracts.Configuration;
using Meridian.Core.Config;

namespace Meridian.Tests.Application.UI;

public sealed class EffectiveConfigurationProjectionTests
{
    [Fact]
    public void AllDeclaredTopLevelSectionsAreRepresentedOnce()
    {
        var config = new AppConfig();
        var declaredDefaults = JsonSerializer.SerializeToElement(config, AppConfigJsonOptions.Write);
        var entries = EffectiveConfigurationProjection.Build(config, []);

        foreach (var property in declaredDefaults.EnumerateObject())
            entries.Should().Contain(entry => entry.Key == property.Name || entry.Key.StartsWith(property.Name + ".", StringComparison.Ordinal));
        entries.Select(entry => entry.Key).Should().OnlyHaveUniqueItems();
        entries.Should().OnlyContain(entry => entry.Source == "default");
    }

    [Fact]
    public void AnnotatesTypedValuesAndSummarizesSymbolsAndLargeArrays()
    {
        var config = new AppConfig(
            Storage: new(Sinks: Enumerable.Repeat("jsonl", 26).ToList()),
            Symbols: [new("TEST1"), new("TEST2")],
            Backfill: new(Enabled: true));
        EnvironmentOverrideInfo[] environment = [
            new() { EnvironmentVariable = "MDC_BACKFILL_ENABLED", ConfigPath = "Backfill:Enabled", IsSet = true },
            new() { EnvironmentVariable = "MDC_SYMBOLS", ConfigPath = "Symbols", IsSet = true }
        ];

        var entries = EffectiveConfigurationProjection.Build(config, environment).ToDictionary(entry => entry.Key);
        entries["backfill.enabled"].Should().Be(new EffectiveConfigurationEntry(
            "backfill.enabled", "true", "env:MDC_BACKFILL_ENABLED", ConfigurationChangeImpact.RestartHost));
        entries["symbols.count"].Should().Be(new EffectiveConfigurationEntry(
            "symbols.count", "2", "env:MDC_SYMBOLS", ConfigurationChangeImpact.Live));
        entries["storage.sinks.count"].Value.Should().Be("26");
        entries.Keys.Should().NotContain("symbols.0").And.NotContain("storage.sinks.0");
    }

    [Fact]
    public void Layers_EnvironmentOverride_ReportsEffectiveValueAndReplacedOverlayValue()
    {
        var saved = new AppConfig(Backfill: new(Enabled: false));
        var effective = saved with { Backfill = new(Enabled: true) };
        EnvironmentOverrideInfo[] environment = [
            new() { EnvironmentVariable = "MDC_BACKFILL_ENABLED", ConfigPath = "Backfill:Enabled", IsSet = true }
        ];

        var entries = EffectiveConfigurationProjection.Build(
            new EffectiveConfigurationLayers(saved, saved, effective, OverlayFileName: null), environment)
            .ToDictionary(entry => entry.Key);

        entries["backfill.enabled"].Value.Should().Be("true");
        entries["backfill.enabled"].Source.Should().Be("env:MDC_BACKFILL_ENABLED");
        entries["backfill.enabled"].OverriddenValue.Should().Be("false");
    }

    [Fact]
    public void Layers_OverlayFile_IsReportedAsTheSourceWithTheSavedValueItReplaced()
    {
        var saved = new AppConfig(Pipeline: new(FinalFlushTimeoutSeconds: 30));
        var overlay = saved with { Pipeline = new(FinalFlushTimeoutSeconds: 90) };

        var entries = EffectiveConfigurationProjection.Build(
            new EffectiveConfigurationLayers(saved, overlay, overlay, "appsettings.Staging.json"), [])
            .ToDictionary(entry => entry.Key);

        entries["pipeline.finalFlushTimeoutSeconds"].Value.Should().Be("90");
        entries["pipeline.finalFlushTimeoutSeconds"].Source.Should().Be("overlay:appsettings.Staging.json");
        entries["pipeline.finalFlushTimeoutSeconds"].OverriddenValue.Should().Be("30");
        entries["backfill.enabled"].Source.Should().Be("default", "unchanged settings keep their file or default source");
    }

    [Fact]
    public void Layers_SensitiveOverride_NeverReportsAReplacedValue()
    {
        var saved = new AppConfig(Backfill: new(Enabled: false));
        var effective = saved with { Backfill = new(Enabled: true) };
        EnvironmentOverrideInfo[] environment = [
            new() { EnvironmentVariable = "MDC_BACKFILL_ENABLED", ConfigPath = "Backfill:Enabled", IsSet = true, IsSensitive = true }
        ];

        var entry = EffectiveConfigurationProjection.Build(
            new EffectiveConfigurationLayers(saved, saved, effective, null), environment)
            .Single(item => item.Key == "backfill.enabled");

        entry.Value.Should().Be("[set]");
        entry.OverriddenValue.Should().BeNull();
    }
}
