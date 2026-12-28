using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Lists London-listed securities whose retained cash dividends in GBP look like pence (rule CA001).
/// Providers state pence as <c>GBp</c>. Before <see cref="ProviderCurrencyCodes"/> that code was
/// upper-cased, so 12.5 pence was retained as 12.50 pounds. The rule only reads: the retained action
/// is evidence, and the correction is a reviewed amendment.
/// <para>
/// A dividend is reported when it is more than <see cref="LargestPlausibleShare"/> of the latest price
/// that states GBP or GBX. A price that states no currency proves nothing here. Without a usable price,
/// a dividend a provider supplied is reported for checking, and one entered by hand is not.
/// </para>
/// </summary>
internal sealed class SecurityPenceDividendRule(
    ISecurityMasterEventStore events, ISecurityMasterPricingStore? prices, ICorporateActionOperationsStore? operations)
{
    public const string RuleId = "CA001";
    public const decimal LargestPlausibleShare = 0.2m;
    private const string London = "XLON";
    private const int MaximumProposals = 500;
    private const int MaximumNamed = 5;

    public async Task<IReadOnlyList<DataQualityRuleViolationDto>> EvaluateAsync(
        IReadOnlyList<SecurityProjectionRecord> securities, DateTimeOffset now, CancellationToken ct)
    {
        var violations = new List<DataQualityRuleViolationDto>();
        foreach (var security in securities.Where(static security => security.Status == SecurityStatusDto.Active
                     && SecurityListingIdentity.ResolvePrimaryListingMic(security.CommonTerms) == London))
        {
            var retained = await events.LoadCorporateActionsAsync(security.SecurityId, ct).ConfigureAwait(false);
            var dividends = CorporateActionEffectiveStateProjector.Project(retained, now)
                .Where(static state => !state.IsCancelled).Select(static state => state.Effective)
                .Where(static action => action.DividendPerShare > 0m && string.Equals(action.Currency?.Trim(), "GBP", StringComparison.Ordinal))
                .OrderByDescending(static action => action.ExDate).ToArray();
            if (dividends.Length == 0)
                continue;

            var price = await LatestPriceInPoundsAsync(security.SecurityId, now, ct).ConfigureAwait(false);
            var suspects = price is { } close
                ? dividends.Where(action => action.DividendPerShare > close.Price * LargestPlausibleShare).ToArray()
                : await SuppliedByAProviderAsync(security.SecurityId, dividends, ct).ConfigureAwait(false);
            if (suspects.Length == 0)
                continue;

            var named = string.Join("; ", suspects.Take(MaximumNamed).Select(static action => FormattableString.Invariant(
                $"{action.CorpActId:D} ex {action.ExDate:yyyy-MM-dd} {action.DividendPerShare:0.########} GBP")));
            var more = suspects.Length > MaximumNamed ? $"; and {suspects.Length - MaximumNamed} more" : string.Empty;
            var basis = price is { } used
                ? FormattableString.Invariant($"above {LargestPlausibleShare:P0} of the latest retained price, {used.Price:0.########} GBP on {used.AsOf:yyyy-MM-dd}")
                : "supplied by a provider, with no retained price in GBP or GBX to check them against";
            violations.Add(new(RuleId, "Dividend May Be Pence Recorded As Pounds", DataQualityRuleCategory.ValueConsistency,
                security.SecurityId, "corporateActions.dividendPerShare",
                $"{suspects.Length} London dividend(s) in GBP are {basis}: {named}{more}. If the provider stated GBp, the amount is pence and 100 times too large. Compare it with the issuer's announcement and amend the action; a large special dividend can be correct.",
                DataQualityRuleSeverity.Warning, now));
        }

        return violations;
    }

    private async Task<(decimal Price, DateTimeOffset AsOf)?> LatestPriceInPoundsAsync(Guid securityId, DateTimeOffset now, CancellationToken ct)
    {
        if (prices is null)
            return null;
        var latest = (await prices.GetRawPricesAsync(securityId, now, ct).ConfigureAwait(false))
            .Where(static price => price.Price > 0m && price.Unit == SecurityPriceUnit.CurrencyPerUnit
                && price.QuoteCurrency is "GBP" or ProviderCurrencyCodes.PenceSterling)
            .MaxBy(static price => price.PriceAsOf);
        return latest is null ? null
            : (latest.QuoteCurrency == ProviderCurrencyCodes.PenceSterling ? latest.Price / 100m : latest.Price, latest.PriceAsOf);
    }

    private async Task<CorporateActionDto[]> SuppliedByAProviderAsync(Guid securityId, CorporateActionDto[] dividends, CancellationToken ct)
    {
        if (operations is null)
            return [];
        var supplied = (await operations.ListSourceProposalsAsync(securityId, null, MaximumProposals, ct).ConfigureAwait(false))
            .Select(static proposal => proposal.AcceptedCorporateActionId).OfType<Guid>().ToHashSet();
        return dividends.Where(action => supplied.Contains(action.CorpActId)).ToArray();
    }
}
