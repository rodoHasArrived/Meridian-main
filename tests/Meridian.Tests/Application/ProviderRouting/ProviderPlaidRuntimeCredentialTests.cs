using FluentAssertions;
using Meridian.Application.ProviderRouting;
using Meridian.Contracts.Api;
using Meridian.Contracts.Plaid;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.FinancialOperations.Banking;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using CoreConfigStore = Meridian.Application.UI.ConfigStore;

namespace Meridian.Tests.Application.ProviderRouting;

public sealed class ProviderPlaidRuntimeCredentialTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-plaid-credential-recovery", Guid.NewGuid().ToString("N"));
    private CoreConfigStore Config => new(Path.Combine(_root, "appsettings.json"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkstationPlaid_OwnedProviderCannotUseLegacyOrOptionsCredentialsAfterTransfer(bool rollback)
    {
        var store = await SetupAsync();
        await new ProviderConnectionService(Config).UpsertForTenantAsync(new CreateProviderConnectionRequest(
            "owned", "plaid", "Owned Plaid connection", ExternalAccountId: "account-a"), "tenant-a", "sandbox");
        var commands = new ProviderRuntimeCredentialService(Config, store);
        var preview = await commands.GetMigrationPreviewAsync("plaid", "owned", "tenant-a");
        await commands.TransferAsync("plaid", "owned", "tenant-a", "transfer",
            preview.AuditMetadata["credentialGeneration"], "operator", false);
        await commands.BindAsync("plaid", "owned", "tenant-a");
        if (rollback)
            await commands.TransferAsync("plaid", "owned", "tenant-a", "transfer", null, "operator", true);
        var client = Substitute.For<IPlaidClient>();
        using var services = CreateServices(new FileProviderCredentialStore(_root, _ => null), client);
        var service = services.GetRequiredService<PlaidWorkstationService>();

        Func<Task> search = () => service.SearchInstitutionsAsync("bank");

        await search.Should().ThrowAsync<InvalidOperationException>().WithMessage("*tenant-aware*");
        client.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task WorkstationPlaid_EntirelyLegacyCredentialsRemainUsableAndOwnershipChangesBlockExistingService()
    {
        var store = await SetupAsync();
        var client = Substitute.For<IPlaidClient>();
        client.SearchInstitutionsAsync(
                Arg.Is<PlaidClientCredentials>(credentials => credentials.ClientId == "synthetic-client" && credentials.Secret == "synthetic-secret"),
                "bank", Arg.Any<IReadOnlyList<PlaidProductDto>>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new PlaidInstitutionSearchResult("bank", [], "synthetic-request"));
        using var services = CreateServices(store, client);
        var service = services.GetRequiredService<PlaidWorkstationService>();
        (await service.SearchInstitutionsAsync("bank")).RequestId.Should().Be("synthetic-request");
        _ = client.Received().SearchInstitutionsAsync(
            Arg.Is<PlaidClientCredentials>(credentials => credentials.ClientId == "synthetic-client" && credentials.Secret == "synthetic-secret"),
            "bank", Arg.Any<IReadOnlyList<PlaidProductDto>>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>());
        client.ClearReceivedCalls();
        await new ProviderConnectionService(Config).UpsertForTenantAsync(new CreateProviderConnectionRequest(
            "owned", "plaid", "Owned Plaid connection", ExternalAccountId: "account-a"), "tenant-a", "sandbox");

        Func<Task> search = () => service.SearchInstitutionsAsync("bank");

        await search.Should().ThrowAsync<InvalidOperationException>().WithMessage("*tenant-aware*");
        client.ReceivedCalls().Should().BeEmpty();
    }

    private ServiceProvider CreateServices(IProviderCredentialStore store, IPlaidClient client)
    {
        var services = new ServiceCollection();
        services.AddSingleton(Config);
        services.AddSingleton(store);
        services.AddSingleton(client);
        services.AddSingleton(Substitute.For<IPlaidConnectionRepository>());
        services.AddSingleton(Substitute.For<IFundAccountService>());
        services.AddSingleton(Substitute.For<IBankingService>());
        services.AddSingleton(PlaidOptions.Default with { ClientId = "unselected-options-client", Secret = "unselected-options-secret" });
        services.AddWorkstationSharedServices(new ConfigurationBuilder().Build());
        return services.BuildServiceProvider();
    }

    private async Task<FileProviderCredentialStore> SetupAsync()
    {
        Directory.CreateDirectory(_root);
        await Config.SaveAsync(new AppConfig(DataRoot: _root));
        var store = new FileProviderCredentialStore(_root, _ => null);
        await store.SaveAsync(new("plaid", new Dictionary<string, string?>
        {
            ["ClientId"] = "synthetic-client",
            ["Secret"] = "synthetic-secret"
        }, "sandbox", "operator"));
        return store;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }
}
