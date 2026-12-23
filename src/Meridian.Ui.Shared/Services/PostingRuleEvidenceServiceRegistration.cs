using Meridian.FinancialOperations.Ledger;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Ui.Shared.Services;

internal static class PostingRuleEvidenceServiceRegistration
{
    /// <summary>Registers the activated-rules setting and the reader for the rule behind a posted journal.</summary>
    public static IServiceCollection AddPostingRuleEvidence(this IServiceCollection services)
    {
        services.TryAddSingleton(sp => PostingRuleActivationOptions.Parse(
            sp.GetService<IConfiguration>()?[PostingRuleActivationOptions.ConfigurationKey]));
        services.TryAddSingleton<IPostedJournalRuleLineageReader, PostedJournalRuleLineageReader>();
        return services;
    }
}
