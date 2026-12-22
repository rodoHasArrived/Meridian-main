using Meridian.Contracts.Workstation;
using Meridian.Ui.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

/// <summary>The desktop posts the shared request unchanged in meaning and presents only what the host answered.</summary>
public sealed class WholeUnitAllocationViewModelTests
{
    private const string Table = "asset, weight, price\nA, 80%, 300\nB, 20%, 90";

    private static WholeUnitAllocationViewModel Create() => new(ApiClientService.Instance) { AvailableCash = "1,000", AssetTable = Table };

    [Fact]
    public void BuildRequest_SendsTheTableAsTypedAndReadsPriceTimeAsUtc()
    {
        var viewModel = Create();
        viewModel.PricesAsOf = "2026-12-22 21:00";

        viewModel.TryBuildRequest(out var request, out var problems).Should().BeTrue(string.Join(" ", problems));

        request.AssetTable.Should().Be(Table);
        request.AvailableCash.Should().Be(1000m);
        request.PricesAsOf.Should().Be(new DateTimeOffset(2026, 12, 22, 21, 0, 0, TimeSpan.Zero));
        request.MaximumPriceAgeHours.Should().Be(24m);
        request.AllowSales.Should().BeFalse();
        request.ShortMarginRate.Should().BeNull();
    }

    [Fact]
    public void BuildRequest_SendsSaleAndShortOptionsOnlyWhenSalesAreAllowed()
    {
        var viewModel = Create();
        viewModel.SaleProceedsFundPurchases = true;
        viewModel.AllowShortPositions = true;
        viewModel.TryBuildRequest(out var without, out _).Should().BeTrue();
        (without.SaleProceedsFundPurchases, without.AllowShortPositions, viewModel.ShowShortLimits).Should().Be((false, false, false));

        viewModel.AllowSales = true;
        viewModel.GrossExposurePercent = "130%";
        viewModel.TryBuildRequest(out var with, out _).Should().BeTrue();
        (with.SaleProceedsFundPurchases, with.AllowShortPositions, with.ShortMarginRate, with.MaximumGrossExposure).Should().Be((true, true, 1.5m, 1.3m));
        viewModel.ShowShortLimits.Should().BeTrue();
    }

    [Fact]
    public async Task Find_WithInvalidFields_NamesEachOneWithoutCallingTheHost()
    {
        var viewModel = Create();
        viewModel.AvailableCash = "lots";
        viewModel.PricesAsOf = "yesterday";

        await viewModel.FindAsync();

        viewModel.StatusText.Should().Be("Fix the inputs before finding quantities.");
        viewModel.DetailText.Should().Contain("Settled cash must be a number").And.Contain("Prices observed at must be a UTC date");
        viewModel.IsBusy.Should().BeFalse();
    }

    [Fact]
    public void Apply_ShowsTradesCostsAndMethods_ThenAnEditRemovesThem()
    {
        var viewModel = Create();
        viewModel.Apply(Result());

        viewModel.Rows.Select(static row => row.Trade).Should().Equal("Buy 3", "Sell 1");
        viewModel.Rows[0].Costs.Should().Be("6.00");
        viewModel.Rows[0].Reached.Should().Be("90%");
        viewModel.Methods.Select(static row => row.Method).Should().Equal("Optimized", "Round down");
        viewModel.Methods[1].Limits.Should().Be("Ending cash 5 is below the required 10.");
        viewModel.StatusText.Should().Contain("no order was created");
        viewModel.DetailText.Should().Contain("10.00 USD is left");

        viewModel.MinimumCash = "50";
        viewModel.Rows.Should().BeEmpty();
        viewModel.Methods.Should().BeEmpty();
        viewModel.StatusText.Should().StartWith("Inputs changed.");
    }

    [Fact]
    public void Apply_ARefusal_ShowsTheReasonAndNoQuantities()
    {
        var viewModel = Create();
        viewModel.Apply(Result() with { Status = "InvalidProblem", IsUsable = false, Plan = null, Comparison = [], Diagnostics = ["The price of 'A' is stale."] });

        viewModel.Rows.Should().BeEmpty();
        viewModel.StatusText.Should().Be("Fix the inputs.");
        viewModel.DetailText.Should().Contain("No quantities are proposed.").And.Contain("The price of 'A' is stale.");
    }

    private static WholeUnitAllocationPreviewResult Result()
    {
        WholeUnitAllocationPlanDto plan = new("Optimized",
            [new("A", 0m, 3m, 3m, 800m, 900m, 0.8m, 0.9m, 1m, 2m, 3m), new("B", 2m, -1m, 1m, 200m, 90m, 0.2m, 0.09m, 0m, 0m, 0m)],
            990m, 0m, 1m, 2m, 3m, 10m, 0m, 0m, 0.99m, 220m, []);
        return new("Optimal", true, "USD", 1000m, new DateTimeOffset(2026, 12, 22, 21, 0, 0, TimeSpan.Zero), plan,
            [plan with { Method = "RoundDown", TrackingCost = 440m, Lines = [], Breaches = ["Ending cash 5 is below the required 10."] }],
            [], ["This is a proposal."], "whole-unit-allocation-v1", "HiGHS 1.16.1");
    }
}
