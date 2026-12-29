using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class CostAndFillPresetsViewModelTests
{
    private static readonly CostAndFillSettingsDto UsEquities = new(
        "PerShare", 0.005m, 1m, null, 5m, 0.1m, 0m, "NextBar", "Conservative");

    private static CostAndFillPresetVersionDto Version(int number, decimal slippage, string reason) => new(
        number, UsEquities with { SlippageBasisPoints = slippage }, "controller@example.test",
        new DateTimeOffset(2026, 12, number, 9, 0, 0, TimeSpan.Zero), reason);

    private static CostAndFillPresetDto Preset(
        string id, string name, bool isDefault, bool isBuiltIn, params CostAndFillPresetVersionDto[] history) =>
        new(id, name, isDefault, isBuiltIn, history[0], history);

    private static CostAndFillPresetCatalogDto Catalog(bool highFrictionIsDefault = false) => new(
        highFrictionIsDefault ? "high-friction" : "default-us-equities",
        [
            Preset("default-us-equities", "Default US equities", !highFrictionIsDefault, true,
                Version(2, 8m, "Broker slippage study"), Version(1, 5m, "Built-in default")),
            Preset("high-friction", "High friction", highFrictionIsDefault, false, Version(1, 25m, "Stress costs")),
        ]);

    private static ApiResponse<T> Ok<T>(T data) where T : class => new() { Success = true, StatusCode = 200, Data = data };

    private static ApiResponse<T> Refused<T>(int status, string body) where T : class =>
        new() { Success = false, StatusCode = status, ErrorMessage = body };

    private sealed class FakeHost
    {
        public CostAndFillPresetCatalogDto Current = Catalog();
        public ApiResponse<CostAndFillPresetDto>? NextWrite;
        public int Loads;
        public CreateCostAndFillPresetRequest? Created;
        public (string Id, UpdateCostAndFillPresetRequest Request)? Updated;
        public SetDefaultCostAndFillPresetRequest? MadeDefault;

        public CostAndFillPresetsViewModel CreateModel() => new(
            _ => { Loads++; return Task.FromResult(Ok(Current)); },
            (request, _) => { Created = request; return Task.FromResult(NextWrite!); },
            (id, request, _) => { Updated = (id, request); return Task.FromResult(NextWrite!); },
            (request, _) => { MadeDefault = request; return Task.FromResult(NextWrite!); });
    }

    [Fact]
    public async Task Refresh_ListsPresetsAndShowsTheDefaultsSettingsAndHistory()
    {
        var model = new FakeHost().CreateModel();

        await model.RefreshAsync();

        model.StatusText.Should().BeEmpty();
        model.Presets.Select(row => row.Name).Should().Equal("Default US equities", "High friction");
        model.Presets[0].Badges.Should().Be("Host default · Built in");
        model.Presets[0].Commission.Should().Be("$0.005 per share, $1.00 minimum");
        model.SelectedPreset!.PresetId.Should().Be("default-us-equities");
        model.DetailTitle.Should().Be("Default US equities, version 2");
        model.DetailSlippage.Should().Be("8 bps");
        model.IsSelectedDefault.Should().BeTrue();
        model.CanMakeDefault.Should().BeFalse();
        model.History.Select(row => row.Change).Should().Equal(
            "Version 2: 2026-12-02 09:00 UTC by controller@example.test: Broker slippage study",
            "Version 1: 2026-12-01 09:00 UTC by controller@example.test: Built-in default");
    }

    [Fact]
    public async Task Revise_SendsTheVersionTheOperatorSawWithTheReason_AndReloads()
    {
        var host = new FakeHost();
        var model = host.CreateModel();
        await model.RefreshAsync();
        model.SelectedPreset = model.Presets.Single(row => row.PresetId == "high-friction");
        host.NextWrite = Ok(Preset("high-friction", "High friction", false, false,
            Version(2, 30m, "Wider spreads"), Version(1, 25m, "Stress costs")));

        model.StartReviseCommand.Execute(null);
        model.EditorTitle.Should().Be("Revise High friction");
        model.SlippageBasisPoints.Should().Be("25");
        model.SlippageBasisPoints = "30";
        model.Reason = "Wider spreads";
        await model.SaveAsync();

        host.Updated!.Value.Id.Should().Be("high-friction");
        host.Updated.Value.Request.Should().Be(new UpdateCostAndFillPresetRequest(
            1, UsEquities with { SlippageBasisPoints = 30m }, "Wider spreads"));
        model.Message.Should().Be("Saved High friction version 2. Earlier runs keep the version they used.");
        model.IsEditing.Should().BeFalse();
        host.Loads.Should().Be(2);
        model.SelectedPreset!.PresetId.Should().Be("high-friction");
    }

    [Fact]
    public async Task Save_RefusesMissingReasonsAndUnchangedVersions_WithoutCallingTheHost()
    {
        var host = new FakeHost();
        var model = host.CreateModel();
        await model.RefreshAsync();

        model.StartReviseCommand.Execute(null);
        await model.SaveAsync();

        model.Problems.Should().Equal(
            CostAndFillPresetsViewModel.ReasonRequiredText,
            CostAndFillPresetsViewModel.NoChangeText);
        host.Updated.Should().BeNull();
        model.IsEditing.Should().BeTrue();
    }

    [Fact]
    public async Task Save_ExplainsAConcurrentEdit_ClosesTheEditorAndReloads()
    {
        var host = new FakeHost();
        var model = host.CreateModel();
        await model.RefreshAsync();
        host.NextWrite = Refused<CostAndFillPresetDto>(409,
            """{"code":"stale_version","error":"Preset 'default-us-equities' is at version 3, not 2."}""");

        model.StartReviseCommand.Execute(null);
        model.SlippageBasisPoints = "9";
        model.Reason = "Concurrent edit";
        await model.SaveAsync();

        model.ErrorText.Should().Be(CostAndFillPresetPresentation.StaleVersionText);
        model.IsEditing.Should().BeFalse();
        host.Loads.Should().Be(2);
    }

    [Fact]
    public async Task Create_StartsFromTheSelectedPresetAndRequiresAName()
    {
        var host = new FakeHost();
        var model = host.CreateModel();
        await model.RefreshAsync();
        host.NextWrite = Ok(Preset("zero-cost", "Zero cost", false, false, Version(1, 0m, "Idea screening")));

        model.StartCreateCommand.Execute(null);
        model.IsCreating.Should().BeTrue();
        model.SlippageBasisPoints.Should().Be("8");
        model.CommissionKind = "Free";
        model.SlippageBasisPoints = "0";
        model.Reason = "Idea screening";
        await model.SaveAsync();
        model.Problems.Should().Equal(CostAndFillPresetsViewModel.NameRequiredText);

        model.Name = "Zero cost";
        await model.SaveAsync();

        host.Created.Should().Be(new CreateCostAndFillPresetRequest(
            "Zero cost", UsEquities with { CommissionKind = "Free", SlippageBasisPoints = 0m }, "Idea screening"));
        model.Message.Should().Be("Created Zero cost at version 1.");
    }

    [Fact]
    public async Task MakeDefault_RequiresAReasonAndSendsTheSelectedPreset()
    {
        var host = new FakeHost();
        var model = host.CreateModel();
        await model.RefreshAsync();
        model.SelectedPreset = model.Presets.Single(row => row.PresetId == "high-friction");
        model.CanMakeDefault.Should().BeTrue();

        await model.MakeDefaultAsync();
        model.Problems.Should().Equal(CostAndFillPresetsViewModel.DefaultReasonRequiredText);
        host.MadeDefault.Should().BeNull();

        host.NextWrite = Ok(Preset("high-friction", "High friction", true, false, Version(1, 25m, "Stress costs")));
        host.Current = Catalog(highFrictionIsDefault: true);
        model.DefaultReason = "Stress quarter";
        await model.MakeDefaultAsync();

        host.MadeDefault.Should().Be(new SetDefaultCostAndFillPresetRequest("high-friction", "Stress quarter"));
        model.Message.Should().Be("High friction is now the host default. Runs that do not choose a preset use it.");
        model.DefaultReason.Should().BeEmpty();
        model.IsSelectedDefault.Should().BeTrue();
    }

    [Fact]
    public async Task Refresh_ShowsTheHostsRefusal()
    {
        var model = new CostAndFillPresetsViewModel(
            _ => Task.FromResult(Refused<CostAndFillPresetCatalogDto>(403, string.Empty)),
            (_, _) => throw new InvalidOperationException(),
            (_, _, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException());

        await model.RefreshAsync();

        model.StatusText.Should().Be(CostAndFillPresetsViewModel.DeniedText);
        model.Presets.Should().BeEmpty();
    }
}
