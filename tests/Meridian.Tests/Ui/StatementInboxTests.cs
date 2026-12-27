using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.Etl;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Infrastructure.Etl;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.Etl;
using Meridian.Storage.FundAccounts;
using Meridian.Storage.Integrations;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed class StatementInboxTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "statement-inbox-" + Guid.NewGuid().ToString("N"));
    private readonly DateTimeOffset _now = new(2026, 12, 1, 13, 0, 0, TimeSpan.Zero);
    private readonly InMemoryFundAccountService _accounts = new();
    private const string Tenant = "t1", Company = "c1", Institution = "Local Bank", Account = "Cash01", Connection = "feed";
    private const string Csv = """
        account,transaction_date,amount,currency,transaction_type,description,transaction_id
        Cash01,2026-12-01,123.456712,USD,deposit,Cash deposit,T01
        """;

    private Task<AccountSummaryDto> CreateAccountAsync(AccountTypeDto type = AccountTypeDto.Bank) =>
        _accounts.CreateAccountAsync(new CreateAccountRequest(Guid.NewGuid(), type, Account, "USD account", "USD",
            _now.AddDays(-30), "test", FundId: Guid.NewGuid(), Institution: Institution));

    private StatementMappingProfileCatalog Catalog => new(new FileStatementMappingProfileStore(_root));

    private BankFeedTransportService Service(AccountSummaryDto account)
    {
        var tenancy = Substitute.For<IFundProfileTenancyRegistry>();
        var fund = account.FundId!.Value.ToString("D");
        tenancy.ResolveAsync(fund, Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership(fund, Tenant, Company));
        return new BankFeedTransportService(_accounts, [new LocalFileSourceReader(new EtlStagingStore(_root))],
            statements: new StatementPublicationCoordinator(Substitute.For<IStatementPublicationStore>(),
                _accounts, Substitute.For<IFundAccountStore>()), profiles: Catalog, tenancy: tenancy);
    }

    private StatementPickup Schedule(AccountSummaryDto account)
    {
        var path = Directory.CreateDirectory(Path.Combine(_root, "drop")).FullName;
        var settings = new Dictionary<string, string?>
        {
            ["Enabled"] = "true",
            ["Owner"] = "test",
            ["TenantId"] = Tenant,
            ["CompanyId"] = Company,
            ["Institution"] = Institution,
            ["ExternalAccountId"] = Account,
            ["IntervalMinutes"] = "30",
            ["Location"] = path,
            ["Kind"] = "Local",
            ["AccountId"] = account.AccountId.ToString("D")
        };
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            settings.ToDictionary(k => "StatementPickup:daily:" + k.Key, k => k.Value)).Build();
        return StatementPickup.Read(config).Single();
    }

    [Fact]
    public async Task Configured_pickup_requires_environment_secrets_and_a_credential_free_location()
    {
        var account = await CreateAccountAsync();
        var settings = new Dictionary<string, string?>
        {
            ["Enabled"] = "true",
            ["Owner"] = "ops",
            ["TenantId"] = Tenant,
            ["CompanyId"] = Company,
            ["Institution"] = Institution,
            ["ExternalAccountId"] = Account,
            ["AccountId"] = account.AccountId.ToString("D"),
            ["IntervalMinutes"] = "45",
            ["Kind"] = "Sftp",
            ["Location"] = "sftp://custody.example/incoming",
            ["Username"] = "read-only",
            ["HostKeySha256Fingerprint"] = "test-pin",
            ["SecretRef"] = "plain"
        };
        StatementPickup Read() => StatementPickup.Read(new ConfigurationBuilder().AddInMemoryCollection(
            settings.ToDictionary(k => "StatementPickup:daily:" + k.Key, k => k.Value)).Build()).Single();
        Action check = () => Read();
        check.Should().Throw<InvalidDataException>();
        settings["SecretRef"] = "env:MERIDIAN_TEST_PICKUP";
        Read().Source.Kind.Should().Be(EtlSourceKind.Sftp);
        settings["Location"] = "sftp://user@custody.example/incoming";
        check.Should().Throw<InvalidDataException>();
        settings["Location"] = "sftp://custody.example/incoming";
        settings.Remove("Owner");
        check.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task Scheduled_source_requires_owner_and_checksum_and_detects_mutation_across_restarts()
    {
        var account = await CreateAccountAsync();
        var feed = Schedule(account);
        var inbox = new StatementInbox(_root, null);
        var service = Service(account);
        Task Tick(int minutes, StatementPickup? job = null) => service.RunPickupsAsync(new(_root, null),
            [job ?? feed], _now.AddMinutes(minutes), NullLogger.Instance, default);
        Task<StatementInboxView> View() => inbox.ListAsync(account, Tenant, Company, default);
        await Tick(0);
        (await View()).Schedules.Single().Outcome.Should().Contain("missing");
        var digest = Sha256Digest.ComputeUtf8(Csv);
        var file = Path.Combine(feed.Source.Location, "closing." + digest + ".csv");
        await File.WriteAllTextAsync(file, Csv[..^6]);
        await Tick(30);
        (await View()).Items.Should().BeEmpty();
        (await View()).Schedules.Single().Outcome.Should().Contain("checksum");
        await File.WriteAllTextAsync(file, Csv);
        var lastWrite = File.GetLastWriteTimeUtc(file);
        await Tick(31);
        await Tick(60, feed with { Company = "other" });
        (await View()).Items.Should().BeEmpty();
        await Task.WhenAll(Tick(60), Tick(60));
        var item = (await View()).Items.Should().ContainSingle().Which;
        item.Id.Should().Be(digest);
        var source = await inbox.OpenAsync(account, Tenant, Company, digest, default);
        source.Content.ToArray().Should().Equal(Encoding.UTF8.GetBytes(Csv));
        source.ExpectedBankCurrency.Should().Be("USD");
        (await inbox.ListAsync(account, Tenant, "other", default)).Items.Should().BeEmpty();
        await File.WriteAllTextAsync(file, Csv.Replace("123.", "124."));
        File.SetLastWriteTimeUtc(file, lastWrite);
        await Tick(90);
        (await View()).Schedules.Single().Outcome.Should().Contain("changed");
        File.Delete(file);
        var change = Csv.Replace("123.", "125.");
        await File.WriteAllTextAsync(Path.Combine(feed.Source.Location, "closing." + Sha256Digest.ComputeUtf8(change) + ".csv"), change);
        await Tick(120);
        (await View()).Schedules.Single().Outcome.Should().Contain("changed");
        (await View()).Items.Should().ContainSingle().Which.Should().BeEquivalentTo(item);
    }

    [Theory]
    [InlineData("Cash01", "Other")]
    [InlineData("USD", "CAD")]
    [InlineData("account,", "ignored,")]
    public async Task Scheduled_source_never_guesses_the_account_or_converts_currency(string before, string after)
    {
        var account = await CreateAccountAsync();
        var feed = Schedule(account);
        var inbox = new StatementInbox(_root, null);
        var bytes = Encoding.UTF8.GetBytes(Csv.Replace(before, after));
        await File.WriteAllBytesAsync(Path.Combine(feed.Source.Location, $"daily.{Sha256Digest.Compute(bytes)}.csv"), bytes);
        await Service(account).RunPickupsAsync(inbox, [feed], _now, NullLogger.Instance, default);
        var view = await inbox.ListAsync(account, Tenant, Company, default);
        view.Items.Should().BeEmpty();
        view.Schedules.Single().Outcome.Should().Contain("currency");
    }

    [Fact]
    public async Task Interrupted_submission_restores_its_exact_review_and_cannot_move_period()
    {
        var account = await CreateAccountAsync();
        var feed = Schedule(account);
        var inbox = new StatementInbox(_root, null);
        var digest = Sha256Digest.ComputeUtf8(Csv);
        await File.WriteAllTextAsync(Path.Combine(feed.Source.Location, $"daily.{digest}.csv"), Csv);
        await Service(account).RunPickupsAsync(inbox, [feed], _now, NullLogger.Instance, default);
        var scope = StatementInbox.Scope(account, Tenant, Company);
        var file = await inbox.OpenAsync(account, Tenant, Company, digest, default);
        var request = new StatementImportCommitRequest(file, CsvStatementConnector.ConnectorId, "custodian", Institution,
            account.AccountId.ToString("D"), Account, new(2026, 12, 1), new(2026, 12, 31), null, "test")
        {
            ReviewId = "approved",
            RowDispositions = [new("row-1", "AcceptAsBreak", "Verify reference")]
        };
        await inbox.PinAsync(scope, digest, request, default);
        var restarted = new StatementInbox(_root, null);
        var pending = (await restarted.ListAsync(account, Tenant, Company, default)).Items.Single().Recovery;
        pending!.PeriodStart.Should().Be(request.PeriodStart);
        pending.PeriodEnd.Should().Be(request.PeriodEnd);
        pending.RowDispositions.Should().Equal(request.RowDispositions);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            restarted.PinAsync(scope, digest, request with { PeriodStart = request.PeriodStart.AddDays(-1) }, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            restarted.PinAsync(scope, digest, request with { RowDispositions = [] }, default));
        await restarted.PinAsync(scope, digest, request, default);
        await restarted.RecordRunAsync(scope, digest, "recovered", default);
        var done = (await restarted.ListAsync(account, Tenant, Company, default)).Items.Single();
        done.Recovery.Should().BeNull();
        done.RunId.Should().Be("recovered");
    }

    [Fact]
    public async Task Custody_statement_reaches_review_and_duplicate_content_retains_one_delivery()
    {
        var account = await CreateAccountAsync(AccountTypeDto.Custody);
        var feed = Schedule(account);
        var inbox = new StatementInbox(_root, null);
        const string csv = """
            account,symbol,quantity,price,cashAmount,activityType,tradeDate,currency
            Cash01,TEST,4,15,0,position,2026-12-01,USD
            """;
        var digest = Sha256Digest.ComputeUtf8(csv);
        foreach (var label in new[] { "close", "second" })
            await File.WriteAllTextAsync(Path.Combine(feed.Source.Location, $"{label}.{digest}.csv"), csv);
        await Service(account).RunPickupsAsync(inbox, [feed], _now, NullLogger.Instance, default);
        var view = await inbox.ListAsync(account, Tenant, Company, default);
        view.Items.Should().ContainSingle().Which.ProfileId.Should().Be("canonical-csv-v1");
        var document = await inbox.OpenAsync(account, Tenant, Company, digest, default);
        var parsed = await new CsvStatementConnector(Catalog).ParseAsync(document, default);
        parsed.Records.Single().Quantity.Should().Be(4);
    }

    [Fact]
    public async Task Cash_rest_requires_fresh_approval_then_opens_as_a_reviewable_bank_statement_once()
    {
        var account = await CreateAccountAsync();
        var binding = StatementInbox.Binding(account, Tenant, Company);
        var store = new FileProviderIntegrationManifestStore(_root);
        var (service, request) = await StageAsync(store, account);
        Task<ProviderIntegrationReconciliationHandoffResultDto> Approve(ProviderIntegrationReconciliationHandoffRequestDto input) =>
            service.HandoffAsync(Tenant, input, default, (_, _) => Task.FromResult<StatementDeliveryAccount?>(binding));
        (await service.HandoffAsync(Tenant, request)).Accepted.Should().BeFalse();
        (await Approve(request with { Reviewed = null })).Accepted.Should().BeFalse();
        (await Approve(request with { Reviewed = new Dictionary<string, IntegrationReviewSelectionDto>() })).Accepted.Should().BeFalse();
        var deliveries = await Task.WhenAll(Approve(request), Approve(request));
        deliveries.Count(d => d.Accepted).Should().Be(1, string.Join(", ", deliveries.SelectMany(d => d.Issues).Select(i => i.Message)));
        var receipt = deliveries.Single(d => d.Accepted);
        receipt.Records.Single().InternalAccountId.Should().Be(account.AccountId.ToString("D"));
        var inbox = new StatementInbox(_root, new FileProviderIntegrationManifestStore(_root));
        (await inbox.ListAsync(account, Tenant, Company, default)).Items.Should().ContainSingle().Which.Id.Should().Be(receipt.HandoffId);
        (await inbox.ListAsync(account, Tenant, "other", default)).Items.Should().BeEmpty();
        (await inbox.ListAsync(account, "other", Company, default)).Items.Should().BeEmpty();
        var document = await inbox.OpenAsync(account, Tenant, Company, receipt.HandoffId!, default);
        var result = await new CsvStatementConnector(Catalog).ParseAsync(document, default);
        result.HasErrors.Should().BeFalse();
        var movement = result.Records.Single();
        movement.Description.Should().Be("Fee, \"example\"");
        movement.CashAmount.Should().Be(-2.123456m);
        movement.ExternalTransactionId.Should().Be("T1");
        var (_, same) = await StageAsync(store, account, run: "run2");
        (await Approve(same)).Accepted.Should().BeFalse();
        var scoped = store.ForTenant(Tenant);
        var connection = await scoped.GetConnectionAsync(Connection);
        await scoped.SaveConnectionAsync(connection! with { State = ProviderIntegrationActivationStateDto.Paused });
        var reopened = await inbox.OpenAsync(account, Tenant, Company, receipt.HandoffId!, default);
        reopened.Content.ToArray().Should().Equal(document.Content.ToArray());
        var row = (await scoped.ListStagingRecordsAsync(receipt.Records.Single().SyncRunId)).Single();
        await scoped.SaveStagingRecordAsync(row with { MappedRecord = JsonSerializer.SerializeToElement(new { changed = true }) });
        await Assert.ThrowsAsync<InvalidDataException>(() => inbox.OpenAsync(account, Tenant, Company, receipt.HandoffId!, default));
    }

    [Fact]
    public async Task An_unactivated_test_mapping_cannot_supply_cash()
    {
        var account = await CreateAccountAsync();
        var store = new FileProviderIntegrationManifestStore(_root);
        var (service, request) = await StageAsync(store, account, activated: false);
        var result = await service.HandoffAsync(Tenant, request, default, (_, _) =>
            Task.FromResult<StatementDeliveryAccount?>(StatementInbox.Binding(account, Tenant, Company)));
        result.Accepted.Should().BeFalse();
        result.Issues.Should().Contain(i => i.Code == "handoff.cash.mapping");
    }

    [Theory]
    [InlineData("pending", "-2", "USD", false)]
    [InlineData("posted", "-2.0000001", "USD", false)]
    [InlineData("posted", "-1000000000000000000", "USD", false)]
    [InlineData("posted", "-2", "CAD", false)]
    [InlineData("posted", "-2", null, true)]
    public async Task Unbooked_unrepresentable_or_defaulted_cash_cannot_be_delivered(string status, string amount,
        string? currency, bool fallback)
    {
        var account = await CreateAccountAsync();
        var store = new FileProviderIntegrationManifestStore(_root);
        var (service, request) = await StageAsync(store, account, status, amount, currency, fallback);
        var result = await service.HandoffAsync(Tenant, request, default, (_, _) =>
            Task.FromResult<StatementDeliveryAccount?>(StatementInbox.Binding(account, Tenant, Company)));
        result.Accepted.Should().BeFalse();
        (await store.ForTenant(Tenant).ListReconciliationHandoffRecordsAsync(Connection)).Should().BeEmpty();
    }

    private async Task<(ProviderIntegrationReconciliationHandoffService, ProviderIntegrationReconciliationHandoffRequestDto)> StageAsync(
        FileProviderIntegrationManifestStore root, AccountSummaryDto account, string status = "posted", string amount = "-2.123456",
        string? currency = "USD", bool fallback = false, string run = "run1", bool activated = true)
    {
        var store = root.ForTenant(Tenant);
        var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-booked-bank-statement-v1")!;
        if (activated)
            manifest = manifest with
            {
                State = ProviderIntegrationActivationStateDto.Active,
                ApprovedBy = "test-operator",
                ApprovedAt = _now
            };
        if (fallback)
            manifest = manifest with
            {
                FieldMappings = manifest.FieldMappings.Select(m => m.TargetField == "amount.currency"
                ? m with { DefaultValue = "USD" } : m).ToArray()
            };
        await store.SaveManifestAsync(manifest);
        await store.SaveConnectionAsync(new(Connection, manifest.ProviderId, manifest.ManifestId, "Test", "test",
            manifest.State, "vault://example", [ProviderCapabilityKindDto.Transactions], "test", _now, _now, activated ? "test-approval" : null));
        var transport = Substitute.For<IProviderIntegrationHttpTransport>();
        var body = JsonSerializer.Serialize(new
        {
            transactions = new[] { new { account_id = Account, meridian_account_id = account.AccountId.ToString("N").ToUpperInvariant(),
                transaction_id = "T1", type = "fee", status, currency, institution = Institution,
                posting_date = "2026-12-01", statement_date = "2026-12-01", signed_amount = amount, description = "Fee, \"example\"" } }
        });
        transport.SendAsync(Arg.Any<ProviderIntegrationHttpRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ProviderIntegrationHttpResponse(200, new Dictionary<string, string>(), body));
        var secrets = Substitute.For<IProviderIntegrationSecretSource>();
        secrets.Read("vault://example").Returns(new ProviderIntegrationSecret("synthetic", new Uri("https://bank.example.com"), Tenant));
        var source = new ProviderIntegrationRestDryRunService(root, transport, null, secrets: secrets);
        if (activated && run == "run1")
        {
            var sync = new ProviderIntegrationSyncOrchestrationService(new ProviderIntegrationSyncPlanningService(root), source, root);
            var due = await sync.RunDueAsync(Tenant, new ProviderIntegrationRunDueSyncRequestDto(Connection, _now, "test", 1,
                new Dictionary<string, IReadOnlyDictionary<string, string>>(), new Dictionary<string, IReadOnlyDictionary<string, string>>()));
            var started = due.Items.Single();
            started.Started.Should().BeTrue(started.Reason);
            started.DryRunResult!.RecordsAccepted.Should().Be(1);
            run = started.SyncRunId!;
        }
        else
        {
            var result = await source.RunRestDryRunAsync(Tenant, new ProviderIntegrationRestDryRunRequestDto(run,
                manifest.ManifestId, Connection, ProviderCapabilityKindDto.Transactions,
                "statement", new Dictionary<string, string>(), new Dictionary<string, string>(), "test", _now, 1));
            result.RecordsAccepted.Should().Be(1);
        }
        var readiness = new ProviderIntegrationPromotionReadinessService(new(root));
        var row = (await readiness.PreviewAsync(Tenant, Connection)).Rows.Single(r => r.SyncRunId == run);
        var request = new ProviderIntegrationReconciliationHandoffRequestDto(Connection, [row.StagingRecordId], "reviewer", _now,
            "approval", null, null)
        {
            Reviewed = new Dictionary<string, IntegrationReviewSelectionDto>
            {
                [row.StagingRecordId] = new(row.Destination?.SourceDigest ?? "", row.InternalAccountId, row.InternalSecurityId)
            }
        };
        return (new(root, readiness), request);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }
}
