using Meridian.Application.Composition;
using Meridian.Contracts.Plaid;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Services;

public static partial class WorkstationServiceCollectionExtensions
{
    /// <summary>
    /// Resolves <see cref="PlaidOptions"/> from host configuration and the <c>PLAID_*</c> environment
    /// fallbacks for the workstation service registration.
    /// </summary>
    private static PlaidOptions ResolvePlaidOptions(IServiceProvider sp)
    {
        var configuration = sp.GetService<IConfiguration>();
        var hostConfiguration = sp.GetService<CompositionConfiguration>() ?? new CompositionConfiguration();
        string? ReadSection(string name) => hostConfiguration.UsesEnvironment
            ? configuration?["Plaid:" + name]
            : hostConfiguration["Plaid:" + name];
        var environment = ParsePlaidEnvironment(
            ReadSection("Environment") ??
            hostConfiguration["PLAID_ENV"] ??
            hostConfiguration["PLAID_ENVIRONMENT"]);
        var products = ParsePlaidProducts(ReadSection("DefaultProducts"));
        return new PlaidOptions(
            Environment: environment,
            ClientId: ReadSection("ClientId") ?? hostConfiguration["PLAID_CLIENT_ID"],
            Secret: ReadSection("Secret") ?? hostConfiguration["PLAID_SECRET"],
            WebhookBaseUrl: ReadSection("WebhookBaseUrl") ?? hostConfiguration["PLAID_WEBHOOK_BASE_URL"],
            WebhookVerificationKeyPem: ReadSection("WebhookVerificationKeyPem") ?? hostConfiguration["PLAID_WEBHOOK_VERIFICATION_KEY_PEM"],
            WebhookVerificationKeyId: ReadSection("WebhookVerificationKeyId") ?? hostConfiguration["PLAID_WEBHOOK_VERIFICATION_KEY_ID"],
            EnableTransfers: ParseBoolean(ReadSection("EnableTransfers")) || ParseBoolean(hostConfiguration["PLAID_ENABLE_TRANSFERS"]),
            EnableInvestments: !ParseBoolean(ReadSection("DisableInvestments")) && !ParseBoolean(hostConfiguration["PLAID_DISABLE_INVESTMENTS"]),
            DefaultProducts: products.Length == 0 ? PlaidOptions.Default.DefaultProducts : products,
            EnableLiveTransfers: ParseBoolean(ReadSection("EnableLiveTransfers")) || ParseBoolean(hostConfiguration["PLAID_ENABLE_LIVE_TRANSFERS"]));
    }

    private static PlaidEnvironmentDto ParsePlaidEnvironment(string? value)
        => value?.Trim().ToLowerInvariant() switch
        {
            "production" => PlaidEnvironmentDto.Production,
            "development" => PlaidEnvironmentDto.Development,
            _ => PlaidEnvironmentDto.Sandbox
        };

    private static PlaidProductDto[] ParsePlaidProducts(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        return value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static item => Enum.TryParse<PlaidProductDto>(item, ignoreCase: true, out var parsed)
                ? parsed
                : (PlaidProductDto?)null)
            .Where(static item => item.HasValue)
            .Select(static item => item!.Value)
            .Distinct()
            .ToArray();
    }

    private static bool ParseBoolean(string? value)
        => bool.TryParse(value, out var parsed) && parsed;
}
