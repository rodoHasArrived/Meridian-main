using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class CostAndFillPresetStoreTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("meridian-cost-presets-");
    private DateTimeOffset _now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    public void Dispose() => _root.Delete(recursive: true);

    private CostAndFillPresetStore CreateStore() => new(_root.FullName, () => _now);

    private static CostAndFillSettingsDto Settings(decimal slippage = 5m, string commission = "PerShare") => new(
        commission, 0.005m, 1m, null, slippage, 0.1m, 0m, "NextBar", "Conservative");

    [Fact]
    public async Task NewHost_HasTheBuiltInDefaultMatchingRequestDefaults()
    {
        var catalog = await CreateStore().GetCatalogAsync();

        catalog.DefaultPresetId.Should().Be(CostAndFillPresetStore.BuiltInPresetId);
        var preset = catalog.Presets.Should().ContainSingle().Subject;
        preset.Name.Should().Be("Default US equities");
        preset.IsBuiltIn.Should().BeTrue();
        preset.IsDefault.Should().BeTrue();
        preset.Current.Version.Should().Be(1);
        CostAndFillPresetStore.ToSettings(preset.Current.Settings).Should().Be(CostAndFillSettings.RequestDefaults);
        preset.Current.Settings.SlippageBasisPoints.Should().Be(5m);
    }

    [Fact]
    public async Task Create_AddsVersionOneWithReasonAndAuditAndSurvivesRestart()
    {
        var created = await CreateStore().CreateAsync(
            new CreateCostAndFillPresetRequest("Zero cost research", Settings(0m, "Free"), "Idea screening without frictions"),
            "analyst@example.test");

        created.PresetId.Should().Be("zero-cost-research");
        created.Current.Version.Should().Be(1);
        created.Current.Reason.Should().Be("Idea screening without frictions");
        created.Current.ChangedBy.Should().Be("analyst@example.test");
        created.IsDefault.Should().BeFalse();

        var reloaded = CreateStore();
        (await reloaded.GetCatalogAsync()).Presets.Select(preset => preset.PresetId)
            .Should().Equal(CostAndFillPresetStore.BuiltInPresetId, "zero-cost-research");
        (await reloaded.GetAuditAsync()).Should().ContainSingle()
            .Which.Should().Be((_now, "analyst@example.test", "Created", "zero-cost-research", 1, "Idea screening without frictions"));
    }

    [Fact]
    public async Task Update_AddsAVersionAndKeepsEveryEarlierVersionUnchanged()
    {
        var store = CreateStore();
        _now = _now.AddHours(1);

        var updated = await store.UpdateAsync(CostAndFillPresetStore.BuiltInPresetId,
            new UpdateCostAndFillPresetRequest(1, Settings(8m), "Broker slippage study, November"), "controller@example.test");

        updated.Current.Version.Should().Be(2);
        updated.Current.Settings.SlippageBasisPoints.Should().Be(8m);
        updated.History.Select(version => version.Version).Should().Equal(2, 1);
        updated.History[1].Settings.SlippageBasisPoints.Should().Be(5m, "earlier versions are never rewritten");
        var (settings, reference) = await store.ResolveAsync(null);
        settings.SlippageBasisPoints.Should().Be(8m);
        reference.Should().Be(new CostAndFillPresetReferenceDto(CostAndFillPresetStore.BuiltInPresetId, "Default US equities", 2));
    }

    [Fact]
    public async Task Update_RefusesStaleVersionsUnchangedSettingsAndMissingReasons()
    {
        var store = CreateStore();
        await store.UpdateAsync(CostAndFillPresetStore.BuiltInPresetId,
            new UpdateCostAndFillPresetRequest(1, Settings(8m), "First edit"), "controller");

        var stale = () => store.UpdateAsync(CostAndFillPresetStore.BuiltInPresetId,
            new UpdateCostAndFillPresetRequest(1, Settings(9m), "Concurrent edit"), "other");
        var unchanged = () => store.UpdateAsync(CostAndFillPresetStore.BuiltInPresetId,
            new UpdateCostAndFillPresetRequest(2, Settings(8m), "No-op"), "controller");
        var noReason = () => store.UpdateAsync(CostAndFillPresetStore.BuiltInPresetId,
            new UpdateCostAndFillPresetRequest(2, Settings(9m), "  "), "controller");

        (await stale.Should().ThrowAsync<CostAndFillPresetException>()).Which.Code.Should().Be("stale_version");
        (await unchanged.Should().ThrowAsync<CostAndFillPresetException>()).Which.Code.Should().Be("no_change");
        (await noReason.Should().ThrowAsync<CostAndFillPresetException>()).Which.Code.Should().Be("reason_required");
        (await store.GetCatalogAsync()).Presets.Single().Current.Version.Should().Be(2);
    }

    [Theory]
    [InlineData(-1, 0.005, 1, null, 0, "Slippage cannot be negative.")]
    [InlineData(5, -0.01, 1, null, 0, "Commission rate cannot be negative.")]
    [InlineData(5, 0.005, 10, 5.0, 0, "Commission maximum cannot be below the minimum.")]
    [InlineData(5, 0.005, 1, null, 1.5, "Volume cap must be between 0 (no cap) and 1.")]
    public async Task InvalidSettings_AreRefusedWithTheReason(
        double slippage, double rate, double minimum, double? maximum, double participation, string problem)
    {
        var settings = new CostAndFillSettingsDto("PerShare", (decimal)rate, (decimal)minimum, (decimal?)maximum,
            (decimal)slippage, 0.1m, (decimal)participation, "NextBar", "Conservative");

        var create = () => CreateStore().CreateAsync(new CreateCostAndFillPresetRequest("Bad", settings, "Testing bounds"), "analyst");

        var failure = (await create.Should().ThrowAsync<CostAndFillPresetException>()).Which;
        failure.Code.Should().Be("invalid_settings");
        failure.Message.Should().Contain(problem);
    }

    [Fact]
    public async Task UnknownEnumNames_AreRefused()
    {
        var create = () => CreateStore().CreateAsync(new CreateCostAndFillPresetRequest("Bad",
            Settings() with { FillTiming = "WheneverConvenient" }, "Testing names"), "analyst");

        (await create.Should().ThrowAsync<CostAndFillPresetException>()).Which.Code.Should().Be("invalid_settings");
    }

    [Fact]
    public async Task SetDefault_MovesTheDefaultForFutureResolutionAndIsAudited()
    {
        var store = CreateStore();
        await store.CreateAsync(new CreateCostAndFillPresetRequest("High friction", Settings(25m), "Stress costs"), "analyst");

        var changed = await store.SetDefaultAsync(new SetDefaultCostAndFillPresetRequest("high-friction", "Stress quarter"), "controller");

        changed.IsDefault.Should().BeTrue();
        var (settings, reference) = await store.ResolveAsync(null);
        settings.SlippageBasisPoints.Should().Be(25m);
        reference.PresetId.Should().Be("high-friction");
        (await store.GetAuditAsync())[0].Action.Should().Be("MadeDefault");
    }

    [Fact]
    public async Task Resolve_UnknownPreset_IsRefused()
    {
        var resolve = () => CreateStore().ResolveAsync("does-not-exist");

        (await resolve.Should().ThrowAsync<CostAndFillPresetException>()).Which.Code.Should().Be("unknown_preset");
    }

    [Fact]
    public async Task DuplicateNames_AreRefusedCaseInsensitively()
    {
        var create = () => CreateStore().CreateAsync(
            new CreateCostAndFillPresetRequest("default us EQUITIES", Settings(), "Duplicate"), "analyst");

        (await create.Should().ThrowAsync<CostAndFillPresetException>()).Which.Code.Should().Be("duplicate_name");
    }

    [Fact]
    public void Settings_ApplyToARequestAndRoundTrip()
    {
        var settings = new CostAndFillSettings(BacktestCommissionKind.Percentage, 2m, 0.5m, 20m, 12m, 0.2m, 0.05m,
            FillTiming.NextBar, FillConservatism.Optimistic);
        var request = new BacktestRequest(new DateOnly(2026, 1, 2), new DateOnly(2026, 1, 30), ["SPY"],
            DefaultExecutionModel: ExecutionModel.BarMidpoint);

        var applied = settings.ApplyTo(request);

        CostAndFillSettings.FromRequest(applied).Should().Be(settings);
        applied.DefaultExecutionModel.Should().Be(ExecutionModel.BarMidpoint, "the fill model stays with the launch route");
        settings.Validate().Should().BeEmpty();
    }

    [Fact]
    public async Task BrokerSchedulePreset_RoundTripsThePinnedScheduleIntoARequest()
    {
        var settings = new CostAndFillSettingsDto("BrokerSchedule", 0m, 0m, null, 5m, 0.1m, 0m, "NextBar", "Conservative",
            "lean.interactive-brokers.fixed", "lean-0ab297a8e6fe");

        var created = await CreateStore().CreateAsync(
            new CreateCostAndFillPresetRequest("IBKR fixed", settings, "Price research runs with IBKR Pro Fixed"), "analyst");
        var reloaded = (await CreateStore().GetCatalogAsync()).Presets.Single(preset => preset.PresetId == created.PresetId);
        var request = CostAndFillPresetStore.ToSettings(reloaded.Current.Settings)
            .ApplyTo(new BacktestRequest(new DateOnly(2026, 1, 2), new DateOnly(2026, 1, 30), ["SPY"]));

        reloaded.Current.Settings.CommissionScheduleId.Should().Be("lean.interactive-brokers.fixed");
        request.CommissionKind.Should().Be(BacktestCommissionKind.BrokerSchedule);
        request.CommissionScheduleId.Should().Be("lean.interactive-brokers.fixed");
        request.CommissionScheduleVersion.Should().Be("lean-0ab297a8e6fe");
    }

    [Theory]
    [InlineData("BrokerSchedule", null, null, "Choose a broker fee schedule.")]
    [InlineData("BrokerSchedule", "lean.axos", null, "Pin the broker fee schedule version.")]
    [InlineData("PerShare", "lean.axos", "lean-8d37eb82315f", "applies only to the BrokerSchedule commission kind")]
    public async Task BrokerScheduleSelection_IsRefusedWhenIncompleteOrOnAnotherKind(string kind, string? id, string? version, string problem)
    {
        var settings = new CostAndFillSettingsDto(kind, 0.005m, 1m, null, 5m, 0.1m, 0m, "NextBar", "Conservative", id, version);

        var create = () => CreateStore().CreateAsync(new CreateCostAndFillPresetRequest("Schedule", settings, "Test"), "analyst");

        var failure = (await create.Should().ThrowAsync<CostAndFillPresetException>()).Which;
        failure.Code.Should().Be("invalid_settings");
        failure.Message.Should().Contain(problem);
    }
}
