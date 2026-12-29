namespace Meridian.Application.Composition;

/// <summary>
/// Process-local evidence that PostgreSQL schemas completed their startup migrations
/// successfully. Client reporting requires the ledger, fund-accounts and fund-structure schemas;
/// setup readiness reads all of them.
/// </summary>
public sealed class DatabaseMigrationReadinessReceipt
{
    private int _securityMasterSchemaReady;
    private int _securityMasterTermsVerified;
    private int _ledgerReady;
    private int _fundAccountsReady;
    private int _fundStructureReady;
    private int _directLendingReady;
    private int _bankingReady;
    private int _moneyMarketReady;
    private int _assetOperationsReady;

    public bool SecurityMasterSchemaReady => Volatile.Read(ref _securityMasterSchemaReady) == 1;

    /// <summary>Startup evidence for setup only. Writers still verify the current floor on every command.</summary>
    public bool SecurityMasterTermsVerified => Volatile.Read(ref _securityMasterTermsVerified) == 1;

    public bool LedgerReady => Volatile.Read(ref _ledgerReady) == 1;

    public bool FundAccountsReady => Volatile.Read(ref _fundAccountsReady) == 1;

    public bool FundStructureReady => Volatile.Read(ref _fundStructureReady) == 1;

    public bool DirectLendingReady => Volatile.Read(ref _directLendingReady) == 1;

    public bool BankingReady => Volatile.Read(ref _bankingReady) == 1;

    public bool MoneyMarketReady => Volatile.Read(ref _moneyMarketReady) == 1;

    public bool AssetOperationsReady => Volatile.Read(ref _assetOperationsReady) == 1;

    internal void SetSecurityMasterSchemaReady(bool ready) => Volatile.Write(ref _securityMasterSchemaReady, ready ? 1 : 0);

    internal void SetSecurityMasterTermsVerified(bool verified) => Volatile.Write(ref _securityMasterTermsVerified, verified ? 1 : 0);

    internal void MarkLedgerReady() => Volatile.Write(ref _ledgerReady, 1);

    internal void MarkFundAccountsReady() => Volatile.Write(ref _fundAccountsReady, 1);

    internal void MarkFundStructureReady() => Volatile.Write(ref _fundStructureReady, 1);

    internal void MarkDirectLendingReady() => Volatile.Write(ref _directLendingReady, 1);

    internal void MarkBankingReady() => Volatile.Write(ref _bankingReady, 1);

    internal void MarkMoneyMarketReady() => Volatile.Write(ref _moneyMarketReady, 1);

    internal void MarkAssetOperationsReady() => Volatile.Write(ref _assetOperationsReady, 1);
}
