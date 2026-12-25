using Meridian.Contracts.Workstation;
using Meridian.Ui.Services;
using Meridian.Ui.Services.Services;

namespace Meridian.Wpf.ViewModels;

/// <summary>What the current holdings would gain or lose if prices, volatility, rates or time changed.</summary>
public sealed class HoldingsScenarioViewModel(ApiClientService api, string? fundAccountId = null)
    : HoldingsStudyViewModel<HoldingsScenarioForm, HoldingsScenarioRequest, HoldingsScenarioDto>(api, new HoldingsScenarioClient(api), HoldingsScenarioForm.Default, fundAccountId)
{
    public string Price { get => Form.Price; set => Edit(Form with { Price = value ?? string.Empty }); }
    public string Volatility { get => Form.Volatility; set => Edit(Form with { Volatility = value ?? string.Empty }); }
    public string Days { get => Form.Days; set => Edit(Form with { Days = value ?? string.Empty }); }
    public string Rate { get => Form.Rate; set => Edit(Form with { Rate = value ?? string.Empty }); }
    public string OptionRate { get => Form.OptionRate; set => Edit(Form with { OptionRate = value ?? string.Empty }); }
    public string DividendYield { get => Form.DividendYield; set => Edit(Form with { DividendYield = value ?? string.Empty }); }
    public string LossLimit { get => Form.LossLimit; set => Edit(Form with { LossLimit = value ?? string.Empty }); }
    public string Symbols { get => Form.Symbols; set => Edit(Form with { Symbols = value ?? string.Empty }); }
    public string Trades { get => Form.Trades; set => Edit(Form with { Trades = value ?? string.Empty }); }

    protected override string RunText => "Reprice holdings";
    protected override string RunningText => "Repricing holdings…";
    protected override string IdPrefix => "HoldingsScenario";
    protected override HoldingsStudyParse<HoldingsScenarioRequest> Parse(HoldingsScenarioForm form) => HoldingsScenarioPresentation.Parse(form);
    protected override HoldingsScenarioForm FormFor(HoldingsScenarioRequest request) => HoldingsScenarioPresentation.FormFor(request);
    protected override HoldingsStudyView Build(HoldingsScenarioDto result) => HoldingsScenarioPresentation.Build(result);
    protected override HoldingsScenarioRequest? Keepable(HoldingsScenarioDto result) => result.Current is null ? null : result.Assumptions;
}
