using Meridian.Application.DirectLending;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.Ledger;
using Meridian.Instruments.AssetOperations;
using Meridian.Instruments.CertificatesOfDeposit;
using Meridian.Instruments.Commodities;
using Meridian.Instruments.CryptoCurrency;
using Meridian.Instruments.Deposits;
using Meridian.Instruments.Derivatives;
using Meridian.Instruments.Equity;
using Meridian.Instruments.Futures;
using Meridian.Instruments.FxSpot;
using Meridian.Instruments.MoneyMarketFunds;
using Meridian.Instruments.Options;
using Meridian.ReferenceData.SecurityMaster;
using Meridian.Storage;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Application.Composition.Features;

/// <summary>
/// Composition adapter between the instrument engines and host-owned storage.
/// The engines do not depend on application or PostgreSQL implementations.
/// </summary>
internal static class InstrumentServiceRegistration
{
    internal static void AddCashFlowEvidence(IServiceCollection services)
    {
        BondInstrumentRegistration.AddCalculation(services);
        services.TryAddSingleton<InstrumentProjectionRegistry>();
        services.TryAddScoped<Meridian.Contracts.CashFlows.IContractualCashFlowPreviewService, ContractualCashFlowPreviewService>();
        services.TryAddScoped<Meridian.Application.SecurityMaster.CashFlow.IFinancialArrangementWorkbenchService, Meridian.Application.SecurityMaster.CashFlow.FinancialArrangementWorkbenchService>();
        // Review B1: read-only shadow comparison of the legacy and contractual cash-flow engines.
        services.TryAddScoped<Meridian.Application.SecurityMaster.CashFlow.CashFlowEngineShadowComparer>();
        services.TryAddSingleton<Meridian.Contracts.CashFlows.IContractualCashFlowRunStore, FileContractualCashFlowRunStore>();
    }

    internal static void AddProjectionStores(IServiceCollection services)
    {
        BondInstrumentRegistration.AddProjectionStore(services);
        services.AddSingleton<IOptionReferenceProjectionStore, PostgresOptionReferenceProjectionStore>();
        services.AddSingleton<IEquityReferenceProjectionStore, PostgresEquityReferenceProjectionStore>();
        services.AddSingleton<IFutureReferenceProjectionStore, PostgresFutureReferenceProjectionStore>();
        services.AddSingleton<IFxSpotReferenceProjectionStore, PostgresFxSpotReferenceProjectionStore>();
        services.AddSingleton<ISwapReferenceProjectionStore, PostgresSwapReferenceProjectionStore>();
        services.AddSingleton<ICommodityReferenceProjectionStore, PostgresCommodityReferenceProjectionStore>();
        services.AddSingleton<ICryptoReferenceProjectionStore, PostgresCryptoReferenceProjectionStore>();
        services.AddSingleton<IDepositReferenceProjectionStore, PostgresDepositReferenceProjectionStore>();
        services.AddSingleton<IMoneyMarketFundReferenceProjectionStore, PostgresMoneyMarketFundReferenceProjectionStore>();
        services.AddSingleton<ICertificateOfDepositReferenceProjectionStore, PostgresCertificateOfDepositReferenceProjectionStore>();
        services.AddSingleton<IDirectLoanReferenceProjectionStore, PostgresDirectLoanReferenceProjectionStore>();
        services.AddSingleton<IStructuredCreditReferenceProjectionStore, PostgresStructuredCreditReferenceProjectionStore>();
    }

    internal static void AddReferenceServices(IServiceCollection services)
    {
        BondInstrumentRegistration.AddReference(services);
        services.AddSingleton<IOptionReferenceService, OptionProjectionService>();
        services.AddSingleton<IOptionChainImportService>(sp => (OptionProjectionService)sp.GetRequiredService<IOptionReferenceService>());
        services.AddSingleton<IEquityReferenceService, EquityProjectionService>();
        services.AddSingleton<IFutureReferenceService, FutureProjectionService>();
        services.AddSingleton<IFxSpotReferenceService, FxSpotProjectionService>();
        services.AddSingleton<ISwapReferenceService, SwapProjectionService>();
        services.AddSingleton<ICommodityReferenceService, CommodityProjectionService>();
        services.AddSingleton<ICryptoReferenceService, CryptoProjectionService>();
        services.AddSingleton<IDepositReferenceService, DepositProjectionService>();
        services.AddSingleton<IMoneyMarketFundReferenceService, MoneyMarketFundProjectionService>();
        services.AddSingleton<ICertificateOfDepositReferenceService, CertificateOfDepositProjectionService>();
        services.AddSingleton<IDirectLoanReferenceService, DirectLoanProjectionService>();
        services.AddSingleton<IStructuredCreditReferenceService, StructuredCreditProjectionService>();
    }

    internal static void AddReferenceDefaults(IServiceCollection services)
    {
        BondInstrumentRegistration.AddDefaults(services);
        services.TryAddSingleton<IOptionReferenceService, NullOptionReferenceService>();
        services.TryAddSingleton<IOptionChainImportService, NullOptionChainImportService>();
        services.TryAddSingleton<IEquityReferenceService, NullEquityReferenceService>();
        services.TryAddSingleton<IFutureReferenceService, NullFutureReferenceService>();
        services.TryAddSingleton<IFxSpotReferenceService, NullFxSpotReferenceService>();
        services.TryAddSingleton<ISwapReferenceService, NullSwapReferenceService>();
        services.TryAddSingleton<ICommodityReferenceService, NullCommodityReferenceService>();
        services.TryAddSingleton<ICryptoReferenceService, NullCryptoReferenceService>();
        services.TryAddSingleton<IDepositReferenceService, NullDepositReferenceService>();
        services.TryAddSingleton<IMoneyMarketFundReferenceService, NullMoneyMarketFundReferenceService>();
        services.TryAddSingleton<ICertificateOfDepositReferenceService, NullCertificateOfDepositReferenceService>();
        services.TryAddSingleton<IDirectLoanReferenceService, NullDirectLoanReferenceService>();
        services.TryAddSingleton<IStructuredCreditReferenceService, NullStructuredCreditReferenceService>();
    }

    internal static void AddDurableAssetOperations(IServiceCollection services, AssetOperationsOptions assetOperationsOptions)
    {
        services.AddSingleton(assetOperationsOptions);
        services.AddSingleton<AssetOperationsMigrationRunner>();
        services.AddSingleton<PostgresAssetOperationsProjectionStore>();
        services.AddSingleton<IAssetOperationsProjectionStore>(sp =>
            sp.GetRequiredService<PostgresAssetOperationsProjectionStore>());
        services.AddSingleton<IInstrumentPositionProjectionStore>(sp =>
            sp.GetRequiredService<PostgresAssetOperationsProjectionStore>());
        services.AddSingleton<IAssetAccountingEventProjectionStore>(sp =>
            sp.GetRequiredService<PostgresAssetOperationsProjectionStore>());
    }

    internal static void AddAssetOperations(IServiceCollection services, bool hasPersistence)
    {
        if (!hasPersistence)
        {
            services.TryAddSingleton<InMemoryAssetOperationsProjectionStore>();
            services.TryAddSingleton<IAssetOperationsProjectionStore>(sp =>
                sp.GetRequiredService<InMemoryAssetOperationsProjectionStore>());
            services.TryAddSingleton<IInstrumentPositionProjectionStore>(sp =>
                sp.GetRequiredService<InMemoryAssetOperationsProjectionStore>());
            services.TryAddSingleton<IAssetAccountingEventProjectionStore>(sp =>
                sp.GetRequiredService<InMemoryAssetOperationsProjectionStore>());
        }
        services.TryAddSingleton<AssetObligationProjectionService>();
        services.TryAddSingleton<IAssetOperationsCommandService, AssetOperationsProjectionCommandService>();
        services.TryAddSingleton<IAssetOperationsQueryService, AssetOperationsReadService>();
        services.TryAddSingleton<IFactorPaydownProjectionService, FactorPaydownProjectionService>();
    }

    internal static AssetOperationsOptions BindAssetOperationsOptions(CompositionConfiguration configuration)
        => new()
        {
            ConnectionString = configuration.BindPostgresConnection<AssetOperationsOptions>(AssetOperationsStartup.ConnectionStringVariable),
            Schema = configuration.GetSchema(AssetOperationsStartup.SchemaVariable, AssetOperationsStartup.DefaultSchema)
        };
}
