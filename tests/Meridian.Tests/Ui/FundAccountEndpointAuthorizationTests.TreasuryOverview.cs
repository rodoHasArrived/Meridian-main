using System.Net;
using System.Text.Json;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Banking;
using Meridian.Contracts.FundStructure;
using Meridian.FinancialOperations.Banking;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.FundAccounts;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

public sealed partial class FundAccountEndpointAuthorizationTests
{
    private const string TreasuryProfile = "?fundProfileId=treasury-demo";
    private const string Overview = UiApiRoutes.FundAccountTreasuryOverview + TreasuryProfile;

    [Fact]
    public async Task TreasuryOverview_OnlyApprovalsAffectOutsideDebtAndFutureFundingCannotChangeCash()
    {
        var root = Directory.CreateTempSubdirectory("treasury-approve-");
        try
        {
            var account = BuildAccount(Guid.NewGuid(), TreasuryFund, "BANK") with { AccountType = AccountTypeDto.Bank };
            await using var app = await CreateAppAsync([account],
                [(AccessScopeKindDto.Fund, TreasuryFund), (AccessScopeKindDto.Account, account.AccountId)],
                includeTenantScope: true, configureServices: services =>
                {
                    services.AddSingleton(TreasuryRegistry());
                    services.AddSingleton(new ExternalLiabilityService(new FilePrivateCapitalRecordStore(root.FullName)));
                });
            using var client = app.GetTestClient();
            var bank = app.Services.GetRequiredService<InMemoryFundAccountService>();
            var date = new DateOnly(2026, 6, 18);
            await bank.RecordBalanceSnapshotAsync(new(account.AccountId, date.AddDays(-1), "USD", 10m, "prior"));
            var cash = await bank.RecordBalanceSnapshotAsync(new(account.AccountId, date, "USD", 0m, "bank",
                PendingSettlement: 0m, ExternalReference: "withheld-reference"));
            var csv = ExternalLiabilityService.LenderStatementHeader + "\r\n" +
                $"{Guid.NewGuid()},,Lender,CreditLine,USD,2026-06-18,9007199254740993.01,,Floating,,SOFR,1.25,2026-09-01,2027-06-30,0.00,Bonds,120,statement";
            using var preview = await client.PostAsJsonAsync(UiApiRoutes.FundAccountLenderStatementPreview + TreasuryProfile,
                new LenderStatementPreviewRequest(csv));
            preview.StatusCode.Should().Be(HttpStatusCode.OK);
            preview.Headers.CacheControl!.NoStore.Should().BeTrue();
            var draft = (await preview.Content.ReadFromJsonAsync<LenderStatementPreviewDto>())!;
            var initial = (await client.GetFromJsonAsync<TreasuryOverviewDto>(Overview))!;
            initial.Liabilities.Facilities.Should().BeEmpty();
            initial.Accounts.Single().IsBank.Should().BeTrue();
            initial.Accounts.Single().SupportsPhysicalProfile.Should().BeTrue();
            var version = initial.Accounts.Single().SubjectVersion;
            var confirm = new ConfirmInstitutionRequest(Guid.NewGuid(), Guid.NewGuid(), "Bank A", account.AccountId, null,
                version, "registry");
            var confirmRoute = UiApiRoutes.FundAccountTreasuryInstitution + TreasuryProfile;
            (await client.PostAsJsonAsync(confirmRoute, confirm with { SubjectVersion = "stale" })).StatusCode
                .Should().Be(HttpStatusCode.Conflict);
            (await client.PostAsJsonAsync(confirmRoute, confirm)).StatusCode.Should().Be(HttpStatusCode.Created);
            var payment = new RecordFundingDateRequest(Guid.NewGuid(), account.AccountId, date.AddDays(5), "USD",
                "Planned draw", 500m, "notice", version);
            var flows = UiApiRoutes.FundAccountTreasuryFunding + TreasuryProfile;
            (await client.PostAsJsonAsync(flows, payment with { AccountId = Guid.NewGuid() })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await client.PostAsJsonAsync(flows, payment with { AccountVersion = "stale" })).StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await client.PostAsJsonAsync(flows, payment)).StatusCode.Should().Be(HttpStatusCode.Created);
            for (var i = 0; i < 2; i++)
                (await client.PostAsJsonAsync(UiApiRoutes.FundAccountExternalLiabilities + TreasuryProfile, draft.Observation))
                    .StatusCode.Should().Be(HttpStatusCode.Created);
            using var response = await client.GetAsync(Overview);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            var json = await response.Content.ReadAsStringAsync();
            json.Should().Contain("\"9007199254740993.01\"").And.NotContain("withheld-reference");
            var result = (await response.Content.ReadFromJsonAsync<TreasuryOverviewDto>())!;
            result.Liabilities.Facilities.Single().History.Should().ContainSingle();
            result.OutsideTotals.Single().PrincipalOutstanding.Should().Be(9007199254740993.01m);
            result.Calendar.Should().HaveCount(3);
            result.Calendar.Single(e => e.SignedAmount != null).ConfirmedInstitution.Should().Be("Bank A");
            result.ByInstitution.Single().KnownAmount.Should().Be("0");
            var accountRoute = UiApiRoutes.FundAccountCashTrace.Replace("{accountId}", account.AccountId.ToString("D")) +
                TreasuryProfile + "&snapshotId=";
            (await client.GetAsync(accountRoute + Guid.NewGuid())).StatusCode.Should().Be(HttpStatusCode.Conflict);
            var trace = (await client.GetFromJsonAsync<TreasuryCashTrace>(accountRoute + cash.SnapshotId))!;
            trace.Reads.Select(row => row.Source).Should().Equal("bank", "prior");
            trace.Reads.First().Cash.Should().Be("0");
            trace.Reads.First().SelectedLessRead.Should().BeNull();
            trace.Reads.Last().SelectedLessRead.Should().Be("-10");
            JsonSerializer.Serialize(trace).Should().NotContain("withheld-reference");
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Theory]
    [InlineData("PlaidCurrentDepositV1", "old-bank-account", true)]
    [InlineData("PlaidCurrentDepositV1", "new-bank-account", false)]
    [InlineData("PlaidTestDepositV1", "old-bank-account", false)]
    [InlineData("PlaidCachedBalance", "old-bank-account", false)]
    public async Task TreasuryOverview_BankIdentityGovernsInstitutionFundingAndCashHistory(
        string source, string external, bool same)
    {
        var root = Directory.CreateTempSubdirectory("treasury-bank-remap-");
        try
        {
            var account = BuildAccount(Guid.NewGuid(), TreasuryFund, "BANK") with { AccountType = AccountTypeDto.Bank };
            await using var app = await CreateAppAsync([account],
                [(AccessScopeKindDto.Fund, TreasuryFund), (AccessScopeKindDto.Account, account.AccountId)],
                includeTenantScope: true, configureServices: services =>
                {
                    services.AddSingleton(TreasuryRegistry());
                    services.AddSingleton(new ExternalLiabilityService(new FilePrivateCapitalRecordStore(root.FullName)));
                });
            using var client = app.GetTestClient();
            var bank = app.Services.GetRequiredService<InMemoryFundAccountService>();
            var date = new DateOnly(2026, 6, 18);
            await bank.RecordBalanceSnapshotAsync(new(account.AccountId, date.AddDays(-1), "USD", 10m,
                "PlaidCurrentDepositV1", ExternalReference: "old-bank-account"));
            var version = (await client.GetFromJsonAsync<TreasuryOverviewDto>(Overview))!.Accounts.Single().SubjectVersion;
            var institution = new ConfirmInstitutionRequest(Guid.NewGuid(), Guid.NewGuid(), "Bank A", account.AccountId,
                null, version, "registry");
            (await client.PostAsJsonAsync(UiApiRoutes.FundAccountTreasuryInstitution + TreasuryProfile, institution))
                .StatusCode.Should().Be(HttpStatusCode.Created);
            var funding = new RecordFundingDateRequest(Guid.NewGuid(), account.AccountId, date.AddDays(1), "USD",
                "Draw", 20m, "notice", version);
            (await client.PostAsJsonAsync(UiApiRoutes.FundAccountTreasuryFunding + TreasuryProfile, funding))
                .StatusCode.Should().Be(HttpStatusCode.Created);
            var selected = await bank.RecordBalanceSnapshotAsync(new(account.AccountId, date, "USD", 15m,
                source, ExternalReference: external));
            var updated = (await client.GetFromJsonAsync<TreasuryOverviewDto>(Overview))!;
            JsonSerializer.Serialize(updated).Should().NotContain("old-bank-account").And.NotContain("new-bank-account");
            (updated.Accounts.Single().SubjectVersion == version).Should().Be(same);
            updated.Calendar.Single().ConfirmedInstitution.Should().Be(same ? "Bank A" : null);
            if (same)
                updated.ByInstitution.Single().KnownAmount.Should().Be("15");
            else
            {
                updated.ByInstitution.Should().BeEmpty();
                updated.Notes.Should().Contain(note => note.Contains("original funding date"));
            }
            if (source != "PlaidCurrentDepositV1")
                updated.Accounts.Single().CashExcluded.Should().NotBeNullOrEmpty();
            var route = UiApiRoutes.FundAccountCashTrace.Replace("{accountId}", account.AccountId.ToString("D")) +
                TreasuryProfile + "&snapshotId=" + selected.SnapshotId;
            var history = (await client.GetFromJsonAsync<TreasuryCashTrace>(route))!;
            history.Reads.Last().SelectedLessRead.Should().Be(same ? "5" : null);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Theory]
    [InlineData(true, false, "company-test")]
    [InlineData(false, true, "company-test")]
    [InlineData(true, true, "foreign")]
    public async Task TreasuryOverview_RefusesIncompleteOrForeignAccountScope(bool fund, bool grant, string company)
    {
        var root = Directory.CreateTempSubdirectory("treasury-forbidden-");
        try
        {
            var account = BuildAccount(Guid.NewGuid(), TreasuryFund, "Held back");
            var scopes = new List<(AccessScopeKindDto, Guid)>();
            if (fund)
                scopes.Add((AccessScopeKindDto.Fund, TreasuryFund));
            if (grant)
                scopes.Add((AccessScopeKindDto.Account, account.AccountId));
            await using var app = await CreateAppAsync([account], scopes, includeTenantScope: true,
                configureServices: services =>
                {
                    services.AddSingleton(TreasuryRegistry(company));
                    services.AddSingleton(new ExternalLiabilityService(new FilePrivateCapitalRecordStore(root.FullName)));
                });
            using var response = await app.GetTestClient().GetAsync(Overview);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await response.Content.ReadAsStringAsync()).Should().NotContain("Held back");
        }
        finally
        {
            root.Delete(true);
        }
    }
}
