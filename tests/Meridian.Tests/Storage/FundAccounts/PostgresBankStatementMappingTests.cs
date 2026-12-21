using System.Text;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Storage.FundAccounts;

public sealed partial class PostgresFinancialSyncStoreTests
{
    [FundAccountDatabaseFact]
    public async Task LegacyBankUpload_ReviewedReplayPreservesBatchAndLineIdentitiesWithoutDuplicatingCash()
    {
        var request = await MappedAsync("bank");
        var service = new PostgresFundAccountService(Store());
        var account = (await service.GetAccountAsync(request.Accounts.Single().AccountId))!;
        var source = Encoding.UTF8.GetBytes("""
            transaction_date,value_date,amount,currency,transaction_type,description,reference,closing_balance,line_sequence,statement_revision
            2026-06-01,2026-06-03,-50000.00,USD,Wire,"Payment, broker",WIRE-001,950000.00,10,2
            2026-06-02,,1250.25,usd,Interest,Deposit interest,,951250.25,20,2
            """);
        var date = new DateOnly(2026, 6, 30);
        const string bank = "Synthetic";
        var batch = BankStatementCsvImportMapper.BuildBatchId(source, account.AccountId, bank, date);
        var legacy = BankStatementCsvImportMapper.Parse(source, account.AccountId, batch, date);
        var command = new IngestBankStatementRequest(batch, account.AccountId, date, bank, null, legacy.Lines,
            "operator", StatementRevision: 2);
        await service.IngestBankStatementAsync(command);
        var root = Directory.CreateTempSubdirectory("bank-mapping-");
        try
        {
            var catalog = new StatementMappingProfileCatalog(new FileStatementMappingProfileStore(root.FullName));
            var reviewed = await BankStatementCsvImportMapper.ReviewAsync(catalog, source, account, bank, date,
                StatementBuiltInProfiles.BankCsvV1ProfileId, "tenant", "company", default);
            reviewed.Preview.PreviewId.Should().NotBeNullOrWhiteSpace();
            reviewed.Mapping.Lines.Should().Equal(legacy.Lines);
            var restarted = new PostgresFundAccountService(Store());
            await restarted.IngestBankStatementAsync(command with { Lines = reviewed.Mapping.Lines });
            var retained = await restarted.GetBankStatementLinesAsync(account.AccountId);
            retained.Should().HaveCount(2);
            retained.Sum(line => line.Amount).Should().Be(-48749.75m);
        }
        finally
        {
            root.Delete(true);
        }
    }
}
