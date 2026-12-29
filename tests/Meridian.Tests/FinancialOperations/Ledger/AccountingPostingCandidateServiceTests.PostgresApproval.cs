using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger;
using Meridian.Ledger;
using Meridian.Tests.Storage;

namespace Meridian.Tests.FinancialOperations.Ledger;

public sealed partial class AccountingPostingCandidateServiceTests
{
    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task ApprovedInterestAccrual_PreservesReviewedAccountsAfterJournalStoreRestart()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var book = await database.JournalStore.SaveLedgerBookAsync(BuildLedgerBook(Guid.NewGuid(), AccountingBasisKindDto.Gaap));
        var period = await database.JournalStore.SavePeriodAsync(BuildPeriod(Guid.NewGuid(), book.LedgerBookId), 0);
        // Interest earned on a custodian cash deposit has a bank receivable and no security position.
        var config = await CreateSeededConfigurationServiceAsync(ledgerBookId: book.LedgerBookId);
        await config.UpsertChartNodeAsync(new("fund-alpha", new ChartOfAccountsNodeDto(
            "accrued-interest", "assets/accrued-interest", "Custody Deposit Interest Receivable", "Asset"),
            "controller", LedgerBookId: book.LedgerBookId));
        var policy = await CreatePolicyServiceAsync([AccountingBasisKindDto.Gaap]);
        var candidateService = new AccountingPostingCandidateService(config,
            new AccountingJournalDraftService(policy, new AccountingBasisProjectionService(policy)));
        var source = Guid.NewGuid();
        var request = BuildCandidateRequest(book.LedgerBookId, period.PeriodId, source, AccountingBasisKindDto.Gaap, "gaap-accrual-v1")
            with
        { EventAmount = 125.12345678905m };
        var preview = await candidateService.BuildCandidateAsync(request);
        preview.ResolvedAccounts!.Select(binding => (binding.Debit, binding.Credit)).Should().BeEquivalentTo(new[]
        {
            (125.12345678905m, 0m), (0m, 125.12345678905m),
        });
        const string approvalId = "reviewed-may-interest";
        var approved = new PostPostingRuleJournalCandidateRequestDto(request, "reviewer", approvalId,
            EvidenceLinks: [ApprovalEvidence("fund-alpha", book.LedgerBookId, source)])
        {
            ExpectedResolvedAccounts = preview.ResolvedAccounts,
        };

        await new AccountingPostingCandidatePostService(candidateService, database.JournalStore).PostCandidateAsync(approved);

        var restarted = database.RestartJournalStore();
        var historical = (await restarted.GetByPeriodAsync(period.PeriodId)).Should().ContainSingle().Subject;
        historical.Entry.Lines.Select(line => (line.Account.Name, line.Account.AccountType, line.Debit, line.Credit))
            .Should().BeEquivalentTo(new[]
            {
                ("Custody Deposit Interest Receivable", LedgerAccountType.Asset, 125.1234567891m, 0m),
                ("Interest Income", LedgerAccountType.Revenue, 0m, 125.1234567891m),
            });
        var evidenceJson = historical.Entry.Metadata.Tags!["posting.resolvedAccounts.v1"];
        var bindings = JsonSerializer.Deserialize<PostingLineAccountBindingDto[]>(evidenceJson, JsonSerializerOptions.Web);
        bindings.Should().BeEquivalentTo(preview.ResolvedAccounts!, options => options.WithStrictOrdering());
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(evidenceJson)));
        historical.Entry.Metadata.EvidenceReferences.Should().ContainSingle(item =>
            item.EvidenceId == approvalId && item.SubjectType == "PostingAccountBinding" && item.ContentHash == expectedHash);
        var replay = await new AccountingPostingCandidatePostService(candidateService, restarted).PostCandidateAsync(approved);
        replay.WasReplay.Should().BeTrue();
        replay.Candidate.ResolvedAccounts.Should().BeEquivalentTo(preview.ResolvedAccounts!, options => options.WithStrictOrdering());
        (await restarted.GetByPeriodAsync(period.PeriodId)).Should().ContainSingle();
    }
}
