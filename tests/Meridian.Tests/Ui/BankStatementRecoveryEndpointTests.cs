using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.FundAccounts;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task BankStatementPublication_UploadHistoryAndRecoveryUseAuthenticatedAccount()
    {
        const string key = "MERIDIAN_DATA_UPLOAD_ROOT";
        var old = Environment.GetEnvironmentVariable(key);
        var root = Path.Combine(Path.GetTempPath(), "meridian-publication-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable(key, root);
        try
        {
            var accounts = new InMemoryFundAccountService();
            var account = await accounts.CreateAccountAsync(CreateBankImportAccountRequest());
            var storage = Substitute.For<IStatementPublicationStore>();
            var bank = Substitute.For<IFundAccountStore>();
            StatementPublicationPlan? plan = null;
            var staged = new StatementPublicationRun(Guid.NewGuid(), account.AccountId, new(2026, 6, 30), 1,
                "USD", "Upload", "bank-csv-v1", 1, "digest", StatementPublicationStatus.Staged, 1, new(2, 1, 1),
                DateTimeOffset.UtcNow);
            storage.StageStatementAsync(Arg.Any<StatementPublicationPlan>(), Arg.Any<ReadOnlyMemory<byte>>(),
                    "Upload", Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    plan = call.ArgAt<StatementPublicationPlan>(0);
                    return Task.FromResult(staged);
                });
            storage.PublishStatementAsync(Arg.Any<StatementAccountScope>(), staged.RunId, Arg.Any<long>(),
                    Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(call => Task.FromResult(call.ArgAt<long>(2) == 1
                    ? staged with { Version = 2, Status = StatementPublicationStatus.Retryable }
                    : staged with
                    {
                        Version = 3,
                        Status = StatementPublicationStatus.Published,
                        ReceiptId = Guid.NewGuid(),
                        BatchId = plan!.BatchId
                    }));
            storage.ListStatementImportsAsync(Arg.Any<StatementAccountScope>(), 0, 25, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<StatementPublicationRun>>([staged with { Status = StatementPublicationStatus.Retryable, Version = 2 }]));
            await using var app = await CreateAppAsync(services =>
            {
                services.AddSingleton<IFundAccountService>(accounts);
                services.AddSingleton(new StatementMappingProfileCatalog(new FileStatementMappingProfileStore(root)));
                services.AddSingleton(new StatementPublicationCoordinator(storage, accounts, bank));
            }, currentUserPermissions: UserPermission.AdminMaintenance);
            var client = app.GetTestClient();
            const string line = "2026-06-30,5.25,USD,ach,Transfer,ref,105.25";
            const string csv = "transaction_date,amount,currency,transaction_type,description,transaction_id,closing_balance\n"
                + line + "\n" + line;
            using var form = BuildBankStatementImportContent(account.AccountId, "JPMorgan", csv);
            using var attempt = await client.PostAsync(UiApiRoutes.WorkstationBankStatementImport, form);
            attempt.StatusCode.Should().Be(HttpStatusCode.Conflict);
            plan.Should().NotBeNull();
            plan!.Counts.Should().Be(staged.Counts);
            plan.ClosingBalance.Should().Be(105.25m);
            plan.Scope.AccountId.Should().Be(account.AccountId);
            plan.Scope.TenantId.Should().NotBeNullOrEmpty();
            plan.Scope.CompanyId.Should().NotBeNullOrEmpty();
            plan.Rows[1].DuplicateOf.Should().Be(plan.Rows[0].Ordinal);
            (await accounts.GetBankStatementLinesAsync(account.AccountId)).Should().BeEmpty();

            var history = UiApiRoutes.WithParam(UiApiRoutes.WorkstationBankStatementPublications, "accountId", account.AccountId.ToString("D"));
            var runs = await client.GetFromJsonAsync<StatementPublicationRun[]>(history, ServerJsonOptions);
            runs!.Single().Status.Should().Be(StatementPublicationStatus.Retryable);
            var retry = UiApiRoutes.WithParam(UiApiRoutes.WithParam(UiApiRoutes.WorkstationBankStatementRetry,
                "accountId", account.AccountId.ToString("D")), "runId", staged.RunId.ToString("D"));
            using var blank = await client.PostAsJsonAsync(retry, new RetryStatementPublicationRequest(2, ""));
            blank.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var foreign = retry.Replace(account.AccountId.ToString("D"), Guid.NewGuid().ToString("D"), StringComparison.Ordinal);
            using var denied = await client.PostAsJsonAsync(foreign, new RetryStatementPublicationRequest(2, "retry"));
            denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            using var response = await client.PostAsJsonAsync(retry, new RetryStatementPublicationRequest(2, "resumed"));
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var receipt = await response.Content.ReadFromJsonAsync<StatementPublicationRun>(ServerJsonOptions);
            receipt!.BatchId.Should().Be(plan.BatchId);
            await storage.Received(1).PublishStatementAsync(plan.Scope, staged.RunId, 2,
                Arg.Is<string>(s => !string.IsNullOrWhiteSpace(s)), "resumed", Arg.Any<CancellationToken>());
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, old);
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }
}
