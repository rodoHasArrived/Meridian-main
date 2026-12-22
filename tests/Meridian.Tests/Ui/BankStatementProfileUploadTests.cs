using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.FundAccounts;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task ReviewedBankUpload_RechecksInputsBeforeApplyingAndKeepsLegacyBatchIdentity()
    {
        var key = "MERIDIAN_DATA_UPLOAD_ROOT";
        var old = Environment.GetEnvironmentVariable(key);
        var root = Path.Combine(Path.GetTempPath(), "meridian-review-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable(key, root);
        try
        {
            var accounts = new InMemoryFundAccountService();
            var account = await accounts.CreateAccountAsync(CreateBankImportAccountRequest());
            var catalog = new StatementMappingProfileCatalog(new FileStatementMappingProfileStore(root));
            await using var app = await CreateAppAsync(services =>
            {
                services.AddSingleton<IFundAccountService>(accounts);
                services.AddSingleton(catalog);
            }, currentUserPermissions: UserPermission.AdminMaintenance);
            var client = app.GetTestClient();
            const string text = "transaction_date,amount,currency,transaction_type,description,closing_balance\n" +
                "2026-06-02,-5.15,USD,fee,Monthly fee,500.01";
            async Task<HttpResponseMessage> Send(string csv, string? preview = null, string bank = "JPMorgan")
            {
                using var form = BuildBankStatementImportContent(account.AccountId, bank, csv);
                form.Add(new StringContent(StatementBuiltInProfiles.BankCsvV1ProfileId), "mappingProfileId");
                form.Add(new StringContent(preview is null ? "true" : "false"), "previewOnly");
                if (preview is not null)
                    form.Add(new StringContent(preview), "previewId");
                return await client.PostAsync(UiApiRoutes.WorkstationBankStatementImport, form);
            }

            using var wrongBank = await Send(text, bank: "Different");
            wrongBank.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            using var response = await Send(text);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var result = await response.Content.ReadFromJsonAsync<BankStatementUploadPreviewDto>(ServerJsonOptions);
            result!.PreviewId.Should().NotBeNullOrEmpty();
            result.Summary!.ClosingBalance.Should().Be(500.01m);
            result.SampleLines.Single().StatementAsOfDate.Should().Be(result.Summary.StatementDate);
            result.SampleLines.Single().StatementRevision.Should().Be(result.Summary.Revision);
            using var mismatch = await Send(text.Replace("USD", "GBP", StringComparison.Ordinal));
            (await mismatch.Content.ReadFromJsonAsync<BankStatementUploadPreviewDto>(ServerJsonOptions))!.PreviewId.Should().BeNull();
            using var stale = await Send(text.Replace("5.15", "7.20", StringComparison.Ordinal), result.PreviewId);
            stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await accounts.GetBankStatementLinesAsync(account.AccountId)).Should().BeEmpty();
            if (Directory.Exists(root))
                Directory.GetFiles(root, "*.csv", SearchOption.AllDirectories).Should().BeEmpty();
            using var commit = await Send(text, result.PreviewId);
            commit.StatusCode.Should().Be(HttpStatusCode.OK);
            var saved = await commit.Content.ReadFromJsonAsync<BankStatementImportResultDto>(ServerJsonOptions);
            saved!.BatchId.Should().Be(Meridian.Ui.Shared.Services.BankStatementCsvImportMapper.BuildBatchId(
                Encoding.UTF8.GetBytes(text), account.AccountId, "JPMorgan"));
            (await accounts.GetBankStatementLinesAsync(account.AccountId)).Single().Amount.Should().Be(-5.15m);
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, old);
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }
}
