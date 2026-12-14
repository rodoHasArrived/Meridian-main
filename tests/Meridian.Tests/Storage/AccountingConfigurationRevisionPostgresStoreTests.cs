using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;
using Npgsql;

namespace Meridian.Tests.Storage;

/// <summary>
/// The PostgreSQL posture of retained configuration revisions (V_ledger_090): append-only, idempotent,
/// content-checked, scoped, and protected against update or delete by the table itself.
/// </summary>
public sealed class AccountingConfigurationRevisionPostgresStoreTests
{
    [Fact]
    public void Migration_defines_an_append_only_revision_table()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "src", "Meridian.Storage")))
            directory = directory.Parent;
        var sql = File.ReadAllText(Path.Combine(
            directory!.FullName, "src", "Meridian.Storage", "Ledger", "Migrations", "V_ledger_090__accounting_configuration_revisions.sql"));

        sql.Should().Contain("create table if not exists __SCHEMA__.accounting_configuration_revisions");
        sql.Should().Contain("primary key (tenant_id, company_id, fund_profile_id, configuration_scope_id, configuration_version)");
        sql.Should().Contain("before update or delete on __SCHEMA__.accounting_configuration_revisions");
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Activation_through_the_service_retains_a_revision_that_reloads_with_its_digest_intact()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var store = database.AccountingConfigurationStore;
        var service = new AccountingConfigurationService(store, store, revisionStore: store);

        foreach (var node in new ChartOfAccountsNodeDto[]
                 {
                     new("cash", "Assets:Cash", "Cash", "Asset"),
                     new("investments", "Assets:Investments", "Investments", "Asset"),
                 })
            await service.UpsertChartNodeAsync(new UpsertChartOfAccountsNodeRequest("fund-pg", node, "maker", TenantId: "tenant-a", CompanyId: "company-a"));
        await service.UpsertTemplateAsync(new UpsertJournalEntryTemplateRequest("fund-pg", new JournalEntryTemplateDto(
            "template-cash-transfer", "Cash transfer", "Reference template",
            [
                new JournalEntryTemplateLineDto("debit-investments", "Assets:Investments", AccountingTemplateLineSideDto.Debit, 1m),
                new JournalEntryTemplateLineDto("credit-cash", "Assets:Cash", AccountingTemplateLineSideDto.Credit, 1m),
            ]), "maker", TenantId: "tenant-a", CompanyId: "company-a"));
        await service.UpsertPostingRuleAsync(new UpsertPostingRuleRequest("fund-pg", Rule("Assets:Investments"), "maker", TenantId: "tenant-a", CompanyId: "company-a"));
        var activated = await service.ActivateAsync(new ActivateAccountingConfigurationRequest(
            "fund-pg", "controller", EvidenceLinks: ["evidence://accounting/configuration/activation-approval"], CompanyId: "company-a", TenantId: "tenant-a"));

        var restarted = new PostgresAccountingConfigurationStore(database.Options);
        var revision = (await restarted.ListRevisionsAsync("fund-pg", null, default, "tenant-a", "company-a")).Should().ContainSingle().Subject;
        revision.ConfigurationVersion.Should().Be(activated.ConfigurationVersion);
        AccountingConfigurationRevisions.IsContentIntact(revision).Should().BeTrue();
        (await restarted.ListRevisionsAsync("fund-pg", null, default, "tenant-b", "company-a")).Should().BeEmpty();

        // Retaining the same revision again is a no-op; different content under the version is refused.
        await restarted.RetainRevisionAsync(revision);
        var conflicting = AccountingConfigurationRevisions.Capture(
            activated with { PostingRules = [Rule("Assets:Cash")] },
            AccountingConfigurationRevisionCaptureDto.Activation,
            DateTimeOffset.UtcNow);
        var conflict = async () => await restarted.RetainRevisionAsync(conflicting);
        await conflict.Should().ThrowAsync<InvalidOperationException>().WithMessage("*never replaced*");

        // The table itself refuses mutation of retained history.
        await using var connection = new NpgsqlConnection(database.Options.ConnectionString);
        await connection.OpenAsync();
        await using var update = connection.CreateCommand();
        update.CommandText = $"update {database.Options.SchemaName}.accounting_configuration_revisions set content_digest = 'x';";
        var mutate = async () => await update.ExecuteNonQueryAsync();
        await mutate.Should().ThrowAsync<PostgresException>().WithMessage("*immutable*");
    }

    private static PostingRuleDto Rule(string debitAccount)
        => new(
            "rule-security-purchase",
            "Cash-settled security purchase",
            "SecurityPurchase",
            TemplateId: string.Empty,
            RuleVersion: "v1",
            Formulas: [new AccountingRuleFormulaDto("source-amount", AccountingRuleFormulaKindDto.SourceAmount, 0m)],
            GeneratedPostings:
            [
                new GeneratedPostingLineDto("debit-investment", debitAccount, AccountingTemplateLineSideDto.Debit, "source-amount", 0m),
                new GeneratedPostingLineDto("credit-cash", "Assets:Cash", AccountingTemplateLineSideDto.Credit, "source-amount", 0m),
            ]);
}
