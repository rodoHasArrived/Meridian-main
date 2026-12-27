namespace Meridian.Contracts.SecurityMaster;

public static class StructuredCashFlowScenarios
{
    /// <summary>Accepts one scenario name or a defined numeric value. A scenario is never a set of flags.</summary>
    public static bool TryParse(string? text, out StructuredCashFlowScenario scenario)
    {
        scenario = default;
        return text is not null && !text.Contains(',')
            && Enum.TryParse(text, ignoreCase: true, out scenario) && Enum.IsDefined(scenario);
    }
}
