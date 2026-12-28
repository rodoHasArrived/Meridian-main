using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;

namespace Meridian.Ui.Shared.Services;

/// <summary>Compares retained evidence. No routing, admission, order or provider call is available here.</summary>
internal static class BrokerOrderTerms
{
    internal static bool Recognized(string intent) => intent is "equity" or "short" or "open-option" or "close-option" or "spread";

    internal static BrokerOrderComparison Describe(string intent, WorkstationBrokerageAccountLinkDto link,
        BrokerReportedAccountStateDto? state, ProviderConnectionCapabilityReportDto? report,
        DateTimeOffset now, TimeSpan staleAfter)
    {
        if (!Recognized(intent))
            throw new ArgumentException("Choose a supported order type.", nameof(intent));
        var gaps = new List<string>();
        var blocks = new List<string>();
        if (state is not null && (link.LinkId is null || link.LinkId != state.LinkId || link.FundAccountId != state.FundAccountId ||
            link.ProviderId != state.ProviderId || link.ConnectionId != state.ConnectionId ||
            link.ExternalAccountId != state.ExternalAccountId || link.Environment != state.Environment || state.SyncedAt < link.LinkedAt))
            state = null;
        if (report is not null && (link.ConnectionId is null || report.ConnectionId != link.ConnectionId ||
            report.Source is not null || !string.Equals(report.ProviderFamilyId, link.ProviderId, StringComparison.OrdinalIgnoreCase)))
            report = null;
        var capability = report?.Capabilities.FirstOrDefault(c => c.Capability == "OrderExecution");
        if (capability is null)
            gaps.Add("Order execution terms unavailable for this connection.");
        else if (report?.Enabled != true || capability.State != "Configured")
            blocks.Add("This connection is not configured for order execution.");
        else if (!report.ProductionReady)
            gaps.Add("Production readiness is unconfirmed.");

        if (report is not null)
        {
            if (report.Accounts is { Count: > 0 } listed)
            {
                if (listed.Where(a => a.ExternalAccountId == link.ExternalAccountId).ToArray() is not [{ Enabled: true }])
                    blocks.Add("No unique enabled account matches this link.");
            }
            else if (report.ExternalAccountId != link.ExternalAccountId)
                gaps.Add("The connection does not confirm this account.");
            if (capability?.Support != "DeclaredByAdapter")
                gaps.Add("The adapter does not declare order support.");
            if (report.Certification?.Expired == true)
                gaps.Add("Connection certification expired.");
        }
        if (string.IsNullOrWhiteSpace(link.Environment))
            gaps.Add("The account environment is unknown.");
        if (state?.Restrictions is { Count: > 0 })
            gaps.Add("Check the restrictions in the broker report.");

        var level = OptionsEntitlement.EffectiveLevel(state?.OptionsApprovedLevel, state?.OptionsTradingLevel);
        var minimum = intent switch
        {
            "open-option" => OptionsEntitlement.OpeningLongLevel,
            "close-option" => OptionsEntitlement.ClosingLevel,
            "spread" => OptionsEntitlement.SpreadLevel,
            _ => 0
        };
        if (state?.ReportedAt is not { } time || time > now || time < link.LinkedAt || now - time > staleAfter)
            gaps.Add("A current broker report is unavailable.");
        if (state?.IsComplete != true)
            gaps.Add("Account evidence is incomplete.");
        if (state?.TradingBlocked == true || state?.AccountBlocked == true)
            blocks.Add("The broker reported a trading or account block.");
        else if (state?.TradingBlocked is null || state.AccountBlocked is null)
            gaps.Add("A block flag was not reported.");
        if (string.IsNullOrWhiteSpace(state?.Status))
            gaps.Add("Account status not reported.");
        else if (!string.Equals(state.Status, "active", StringComparison.OrdinalIgnoreCase))
            blocks.Add("The account was not reported active.");
        if (intent == "short")
        {
            if (state?.ShortingEnabled is null)
                gaps.Add("Short permission unknown.");
            else if (state.ShortingEnabled != true)
                blocks.Add("The broker disabled short sales.");
            if (string.Equals(state?.MarginRegime, "Cash", StringComparison.OrdinalIgnoreCase))
                blocks.Add("Cash account.");
            else if (state?.MarginRegime is not ("RegulationT" or "PortfolioMargin"))
                gaps.Add("Margin terms unknown.");
        }
        if (minimum > 0)
        {
            if (state?.OptionsApprovedLevel is null)
                gaps.Add("Options approval not reported.");
            if (level < minimum)
                blocks.Add($"Requires options level {minimum}. The effective level is {level}.");
        }
        var detail = state is null ? null : string.Join(" · ", new[]
        {
            state.Status ?? "Status unknown",
            state.TradingBlocked == false && state.AccountBlocked == false ? "Both blocks reported clear" :
                state.TradingBlocked == true || state.AccountBlocked == true ? "Block reported" : "Blocks unknown",
            intent == "short" ? state.ShortingEnabled switch { true => "Shorting enabled", false => "Shorting disabled", _ => "Shorting unknown" } :
                minimum > 0 ? $"Options {level?.ToString() ?? "unknown"} of {minimum} required" : state.MarginRegime ?? "Margin terms unknown"
        });
        return new(intent, blocks.Count > 0 ? "Blocked" : gaps.Count > 0 ? "Evidence missing" : "Terms consistent",
            capability?.Support, capability?.State, detail, state?.ReportedAt, [.. blocks, .. gaps]);
    }
}
