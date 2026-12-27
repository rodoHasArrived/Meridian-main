using System.Net;
using FluentAssertions;
using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.AccountingSystem.TrialBalanceExchange;
using Meridian.FinancialOperations.AccountingSystem;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.ProviderSdk.AccountingSystem;
using Meridian.Storage.Columnar;
using Meridian.Storage.Ledger;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// End-to-end meridian.trial-balance v1 exchange: stage, preview, accept as external evidence,
/// reconcile against the posted ledger, repeat, revise, export and re-import. The ledger fixture
/// posts 100.25 debit to account "100" (Asset) and 100.25 credit to "300" (Equity) in January 2026.
/// </summary>
public sealed partial class AccountingSystemIntegrationServiceTests
{
    private const string TrialBalanceHeader = "account_code,account_name,account_type,currency,debit,credit,as_of_date";

    private static TrialBalanceFileRequestDto TrialBalanceFile(string content, string fundProfileId = "default-fund") => new(
        "vendor-tb-2026-01.csv", content, fundProfileId, ExternalGlLedgerBookId,
        new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), TrialBalanceFileBalanceScopeDto.PeriodActivity,
        SourceSystem: "synthetic-gl");

    private static string TrialBalanceCsv(decimal cash, decimal capital) =>
        $"{TrialBalanceHeader}\n100,Cash,Asset,USD,{cash},,2026-01-31\n300,Capital,Equity,USD,,{capital},2026-01-31\n";

    private static AccountingSystemIntegrationService CreateTrialBalanceService(ILedgerJournalStore? ledger = null)
        => CreateService(
            ledger ?? CreateMatchedFixtureLedgerStore([("100", LedgerAccountType.Asset, 100.25m, 0m), ("300", LedgerAccountType.Equity, 0m, 100.25m)]),
            new TrialBalanceFileAccountingProvider());

    [Fact]
    public async Task TrialBalanceFile_PreviewWritesNothing()
    {
        var service = CreateTrialBalanceService();

        var preview = await service.PreviewTrialBalanceFileAsync(TrialBalanceFile(TrialBalanceCsv(100.25m, 100.25m)));

        preview.CanAccept.Should().BeTrue();
        preview.Classification.Should().Be(TrialBalanceFileClassificationDto.New);
        preview.Rows.Should().HaveCount(2);
        service.ListTrialBalanceFileReceipts("default-fund", ExternalGlLedgerBookId).Should().BeEmpty();
        var latest = await service.GetLatestImportAsync(TrialBalanceFileSchema.ProviderId, "default-fund", ExternalGlLedgerBookId);
        latest.TrialBalance.Should().BeEmpty();
        latest.Summary.Warnings.Should().Contain(warning => warning.Contains("No trial-balance file has been accepted"));
    }

    [Fact]
    public async Task TrialBalanceFile_AcceptedOnceReconcilesAndRepeatingItChangesNothing()
    {
        var service = CreateTrialBalanceService();
        var file = TrialBalanceFile(TrialBalanceCsv(100.25m, 100.25m));
        var preview = await service.PreviewTrialBalanceFileAsync(file);

        var accepted = await service.AcceptTrialBalanceFileAsync(new(file, preview.PreviewToken, "controller"));

        accepted.AlreadyAccepted.Should().BeFalse();
        accepted.Receipt.Classification.Should().Be(TrialBalanceFileClassificationDto.New);
        accepted.Import.Summary.ProviderId.Should().Be("trial-balance-file");
        accepted.Import.Summary.EvidenceReferences.Should().Contain($"trial-balance-file:sha256:{preview.ContentSha256}");
        var reconciliation = await service.ReconcileLatestAsync(TrialBalanceFileSchema.ProviderId, "default-fund", ExternalGlLedgerBookId);
        reconciliation.MatchedCount.Should().Be(2);
        reconciliation.BreakCount.Should().Be(0);
        reconciliation.PostingEnabled.Should().BeFalse();

        var repeatPreview = await service.PreviewTrialBalanceFileAsync(file);
        repeatPreview.Classification.Should().Be(TrialBalanceFileClassificationDto.Unchanged);
        var repeat = await service.AcceptTrialBalanceFileAsync(new(file, repeatPreview.PreviewToken, "controller"));

        repeat.AlreadyAccepted.Should().BeTrue();
        repeat.Receipt.ReceiptId.Should().Be(accepted.Receipt.ReceiptId);
        service.ListTrialBalanceFileReceipts("default-fund", ExternalGlLedgerBookId).Should().ContainSingle();
    }

    [Fact]
    public async Task TrialBalanceFile_PreviewCannotAuthorizeADifferentReading()
    {
        var service = CreateTrialBalanceService();
        var file = TrialBalanceFile(TrialBalanceCsv(100.25m, 100.25m));
        var preview = await service.PreviewTrialBalanceFileAsync(file);
        var reread = file with
        {
            ColumnMap = new Dictionary<string, string> { ["account_name"] = "account_code" }
        };

        var act = () => service.AcceptTrialBalanceFileAsync(new(reread, preview.PreviewToken, "controller"));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*preview is stale*");
        service.ListTrialBalanceFileReceipts("default-fund", ExternalGlLedgerBookId).Should().BeEmpty();
    }

    [Fact]
    public async Task TrialBalanceFile_PreviewGoesStaleWhenAnotherFileIsAcceptedForTheScope()
    {
        var service = CreateTrialBalanceService();
        var first = TrialBalanceFile(TrialBalanceCsv(100.25m, 100.25m));
        var second = TrialBalanceFile(TrialBalanceCsv(120m, 120m));
        var firstPreview = await service.PreviewTrialBalanceFileAsync(first);
        var secondPreview = await service.PreviewTrialBalanceFileAsync(second);
        await service.AcceptTrialBalanceFileAsync(new(first, firstPreview.PreviewToken, "controller"));

        var act = () => service.AcceptTrialBalanceFileAsync(new(second, secondPreview.PreviewToken, "controller"));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*preview is stale*");
    }

    [Fact]
    public async Task TrialBalanceFile_UnbalancedFileCannotBeAccepted()
    {
        var service = CreateTrialBalanceService();
        var file = TrialBalanceFile(TrialBalanceCsv(10000m, 9500m));
        var preview = await service.PreviewTrialBalanceFileAsync(file);

        preview.CanAccept.Should().BeFalse();
        preview.Issues.Should().Contain(issue => issue.Code == "UNBALANCED_CURRENCY");
        var act = () => service.AcceptTrialBalanceFileAsync(new(file, preview.PreviewToken, "controller"));
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*blocking issues*");
    }

    [Fact]
    public async Task TrialBalanceFile_LedgerBookOfAnotherFundIsRefused()
    {
        var service = CreateTrialBalanceService();

        var preview = await service.PreviewTrialBalanceFileAsync(TrialBalanceFile(TrialBalanceCsv(100.25m, 100.25m), "other-fund"));

        preview.CanAccept.Should().BeFalse();
        preview.Issues.Should().Contain(issue => issue.Code == "LEDGER_BOOK_SCOPE_MISMATCH");
    }

    [Fact]
    public async Task TrialBalanceFile_MatchingRowCountsWithDifferentAmountsAreBreaks()
    {
        var service = CreateTrialBalanceService();
        var file = TrialBalanceFile(TrialBalanceCsv(100m, 100m));
        var preview = await service.PreviewTrialBalanceFileAsync(file);
        await service.AcceptTrialBalanceFileAsync(new(file, preview.PreviewToken, "controller"));

        var reconciliation = await service.ReconcileLatestAsync(TrialBalanceFileSchema.ProviderId, "default-fund", ExternalGlLedgerBookId);

        reconciliation.Rows.Should().HaveCount(2);
        reconciliation.MatchedCount.Should().Be(0);
        reconciliation.BreakCount.Should().Be(2);
        reconciliation.Rows.Single(row => row.AccountCode == "100").Variance.Should().Be(-0.25m);
        reconciliation.Rows.Single(row => row.AccountCode == "300").Variance.Should().Be(0.25m);
        reconciliation.TotalExternalDebits.Should().Be(100m);
        reconciliation.TotalMeridianDebits.Should().Be(100.25m);
    }

    [Fact]
    public async Task TrialBalanceFile_CorrectedFileIsARevisionThatKeepsTheOriginalReceipt()
    {
        var service = CreateTrialBalanceService();
        var original = TrialBalanceFile(TrialBalanceCsv(100m, 100m));
        var originalPreview = await service.PreviewTrialBalanceFileAsync(original);
        var first = await service.AcceptTrialBalanceFileAsync(new(original, originalPreview.PreviewToken, "controller"));
        var corrected = TrialBalanceFile(TrialBalanceCsv(120m, 120m));

        var correctedPreview = await service.PreviewTrialBalanceFileAsync(corrected);
        var second = await service.AcceptTrialBalanceFileAsync(new(corrected, correctedPreview.PreviewToken, "controller"));

        correctedPreview.Classification.Should().Be(TrialBalanceFileClassificationDto.Revision);
        correctedPreview.RetainedContentSha256.Should().Be(originalPreview.ContentSha256);
        correctedPreview.Issues.Should().Contain(issue => issue.Code == "SUPERSEDES_ACCEPTED_FILE");
        second.Receipt.SupersedesContentSha256.Should().Be(originalPreview.ContentSha256);
        var receipts = service.ListTrialBalanceFileReceipts("default-fund", ExternalGlLedgerBookId);
        receipts.Should().HaveCount(2);
        receipts.Single(receipt => receipt.ReceiptId == first.Receipt.ReceiptId).Rows
            .Single(row => row.AccountCode == "100").Debit.Should().Be(100m);
        var latest = await service.GetLatestImportAsync(TrialBalanceFileSchema.ProviderId, "default-fund", ExternalGlLedgerBookId);
        latest.TrialBalance.Single(line => line.AccountCode == "100").Debit.Should().Be(120m);
    }

    [Fact]
    public async Task TrialBalanceFile_MeridianExportReimportsAndReconcilesWithoutBreaks()
    {
        var service = CreateTrialBalanceService();

        var export = await service.ExportTrialBalanceFileAsync(new(
            "default-fund", ExternalGlLedgerBookId, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31),
            TrialBalanceFileBalanceScopeDto.PeriodActivity));

        export.Content.Should().Be(
            "schema_version,account_code,account_name,account_type,currency,debit,credit,as_of_date,external_account_id,source_record_id\n"
            + "1,100,100,Asset,USD,100.25,0,2026-01-31,100,\n"
            + "1,300,300,Equity,USD,0,100.25,2026-01-31,300,\n");
        export.RowCount.Should().Be(2);
        export.Parquet.Should().BeNull("the CSV is the contract; Parquet is written only on request");
        export.Limitations.Should().Contain(limitation => limitation.Contains("functional currency (USD)"));

        var file = TrialBalanceFile(export.Content) with { FileName = export.FileName, SourceSystem = "meridian" };
        var preview = await service.PreviewTrialBalanceFileAsync(file);
        preview.CanAccept.Should().BeTrue();
        preview.Issues.Should().NotContain(issue => issue.Code == "UNMAPPED_COLUMNS");
        await service.AcceptTrialBalanceFileAsync(new(file, preview.PreviewToken, "controller"));

        var reconciliation = await service.ReconcileLatestAsync(TrialBalanceFileSchema.ProviderId, "default-fund", ExternalGlLedgerBookId);
        reconciliation.MatchedCount.Should().Be(2);
        reconciliation.BreakCount.Should().Be(0);
        reconciliation.Rows.Should().OnlyContain(row => row.Variance == 0m);
    }

    [Fact]
    public async Task TrialBalanceFile_ParquetExportHoldsTheSameRowsWithExactAmounts()
    {
        var export = await CreateTrialBalanceService().ExportTrialBalanceFileAsync(new(
            "default-fund", ExternalGlLedgerBookId, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31),
            TrialBalanceFileBalanceScopeDto.PeriodActivity, IncludeParquet: true));

        export.Parquet!.FileName.Should().Be(Path.ChangeExtension(export.FileName, ".parquet"));
        var bytes = Convert.FromBase64String(export.Parquet.ContentBase64);
        export.Parquet.ContentSha256.Should().Be(Meridian.Contracts.Integrity.Sha256Digest.Compute(bytes));
        await using var reader = await Parquet.ParquetReader.CreateAsync(new MemoryStream(bytes));
        reader.Schema.GetDataFields().Select(field => field.Name).Should().Equal(TrialBalanceFileSchema.CanonicalColumns);
        using var group = reader.OpenRowGroupReader(0);
        async Task<object?[]> Column(string name)
            => (await group.ReadColumnAsync(reader.Schema.GetDataFields().Single(field => field.Name == name))).Data.Cast<object?>().ToArray();
        (await Column("account_code")).Should().Equal("100", "300");
        (await Column("debit")).Should().Equal(100.25m, 0m);
        (await Column("credit")).Should().Equal(0m, 100.25m);
    }

    [Fact]
    public async Task TrialBalanceFile_CumulativeExportRoundTripsOnTheReconciliationBasis()
    {
        var service = CreateTrialBalanceService();
        var export = await service.ExportTrialBalanceFileAsync(new(
            "default-fund", ExternalGlLedgerBookId, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31),
            TrialBalanceFileBalanceScopeDto.CumulativeBalances, FiscalYearStart: new DateOnly(2026, 1, 1)));
        var file = TrialBalanceFile(export.Content) with
        {
            BalanceScope = TrialBalanceFileBalanceScopeDto.CumulativeBalances,
            FiscalYearStart = new DateOnly(2026, 1, 1)
        };

        var preview = await service.PreviewTrialBalanceFileAsync(file);
        var accepted = await service.AcceptTrialBalanceFileAsync(new(file, preview.PreviewToken, "controller"));

        accepted.Import.Summary.TrialBalanceBasis.Should().NotBeNull();
        var reconciliation = await service.ReconcileLatestAsync(TrialBalanceFileSchema.ProviderId, "default-fund", ExternalGlLedgerBookId);
        reconciliation.MatchedCount.Should().Be(2);
        reconciliation.BreakCount.Should().Be(0);
    }

    [Fact]
    public async Task TrialBalanceFile_ForeignCurrencyBalancesAreReportedNotConverted()
    {
        var service = CreateTrialBalanceService();
        var content = $"{TrialBalanceHeader}\n100,Cash,Asset,EUR,100.25,,2026-01-31\n300,Capital,Equity,EUR,,100.25,2026-01-31\n";
        var file = TrialBalanceFile(content);
        var preview = await service.PreviewTrialBalanceFileAsync(file);
        preview.Issues.Should().Contain(issue => issue.Code == "FOREIGN_CURRENCY_BALANCES");
        await service.AcceptTrialBalanceFileAsync(new(file, preview.PreviewToken, "controller"));

        var reconciliation = await service.ReconcileLatestAsync(TrialBalanceFileSchema.ProviderId, "default-fund", ExternalGlLedgerBookId);

        reconciliation.MatchedCount.Should().Be(0);
        reconciliation.Rows.Should().OnlyContain(row => row.ExternalCurrency == "EUR" && row.MeridianCurrency == "USD"
            && row.Status == AccountingSystemReconciliationStatusDto.Variance);
    }

    [Fact]
    public async Task TrialBalanceFile_ReceiptsAndImportSurviveARestart()
    {
        var directory = Path.Combine(Path.GetTempPath(), "meridian-tb-file-" + Guid.NewGuid().ToString("N"));
        try
        {
            var ledger = CreateMatchedFixtureLedgerStore([("100", LedgerAccountType.Asset, 100.25m, 0m), ("300", LedgerAccountType.Equity, 0m, 100.25m)]);
            AccountingSystemIntegrationService Create() => new(
                new IAccountingSystemProvider[] { new TrialBalanceFileAccountingProvider() }, ledger, null,
                new AccountingSystemIntegrationStateStore(directory));
            var first = Create();
            var file = TrialBalanceFile(TrialBalanceCsv(100.25m, 100.25m));
            var preview = await first.PreviewTrialBalanceFileAsync(file);
            var accepted = await first.AcceptTrialBalanceFileAsync(new(file, preview.PreviewToken, "controller"));

            var restarted = Create();

            restarted.ListTrialBalanceFileReceipts("default-fund", ExternalGlLedgerBookId)
                .Should().ContainSingle().Which.ReceiptId.Should().Be(accepted.Receipt.ReceiptId);
            (await restarted.PreviewTrialBalanceFileAsync(file)).Classification.Should().Be(TrialBalanceFileClassificationDto.Unchanged);
            (await restarted.ReconcileLatestAsync(TrialBalanceFileSchema.ProviderId, "default-fund", ExternalGlLedgerBookId))
                .MatchedCount.Should().Be(2);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // A general ledger numbers its accounts its own way: 1010/3000 here are Meridian's "100"/"300".
    private static string VendorCsv(string asOf = "2026-01-31", bool withCapital = true) =>
        $"{TrialBalanceHeader},external_account_id\n1010,Cash at bank,Asset,USD,100.25,,{asOf},gl-cash\n"
        + (withCapital
            ? $"3000,Partners' capital,Equity,USD,,100.25,{asOf},gl-capital\n"
            : $"3999,Suspense,Equity,USD,,100.25,{asOf},gl-suspense\n");

    private static AccountingSystemMappingProfileUpsertRequestDto VendorMapping(
        IReadOnlyDictionary<string, string> accounts, params string[] evidence) => new(
        new ExternalGlMappingProfileDto("tb-file-map", TrialBalanceFileSchema.ProviderId, "File accounts", DateTimeOffset.UtcNow,
            [], accounts, AccountingCertificationStateDto.Certified),
        "controller", TrialBalanceFileSchema.ProviderId, "default-fund", ExternalGlLedgerBookId, EvidenceLinks: evidence);

    private static readonly IReadOnlyDictionary<string, string> VendorAccounts =
        new Dictionary<string, string> { ["100"] = "gl-cash", ["300"] = "gl-capital" };

    private static async Task<TrialBalanceFileAcceptResultDto> AcceptAsync(AccountingSystemIntegrationService service, TrialBalanceFileRequestDto file)
    {
        var preview = await service.PreviewTrialBalanceFileAsync(file);
        preview.CanAccept.Should().BeTrue();
        return await service.AcceptTrialBalanceFileAsync(new(file, preview.PreviewToken, "controller"));
    }

    private static Task<AccountingSystemReconciliationSummaryDto> ReconcileFileAsync(AccountingSystemIntegrationService service)
        => service.ReconcileLatestAsync(TrialBalanceFileSchema.ProviderId, "default-fund", ExternalGlLedgerBookId);

    [Fact]
    public async Task TrialBalanceFile_CertifiedMappingPairsPeriodActivityAccounts()
    {
        var service = CreateTrialBalanceService();
        await AcceptAsync(service, TrialBalanceFile(VendorCsv()));

        var unmapped = await ReconcileFileAsync(service);
        unmapped.MatchedCount.Should().Be(0);
        unmapped.BreakCount.Should().Be(4);
        unmapped.AppliedMappingProfileId.Should().BeNull();

        await service.UpsertMappingProfileAsync(VendorMapping(VendorAccounts, "approval:external-gl-mapping:tb-file-map"));

        var mapped = await ReconcileFileAsync(service);
        mapped.MatchedCount.Should().Be(2);
        mapped.BreakCount.Should().Be(0);
        mapped.AppliedMappingProfileId.Should().Be("tb-file-map");
        mapped.MappedAccountCount.Should().Be(2);
        mapped.Rows.Select(static row => row.AccountCode).Should().Equal("100", "300");
    }

    [Fact]
    public async Task TrialBalanceFile_UncertifiedMappingIsNotApplied()
    {
        var service = CreateTrialBalanceService();
        await AcceptAsync(service, TrialBalanceFile(VendorCsv()));

        // No evidence naming the profile: the service keeps the mapping as a draft.
        var saved = await service.UpsertMappingProfileAsync(VendorMapping(VendorAccounts));

        saved.CertificationState.Should().Be(AccountingCertificationStateDto.Draft);
        var reconciliation = await ReconcileFileAsync(service);
        reconciliation.MatchedCount.Should().Be(0);
        reconciliation.AppliedMappingProfileId.Should().BeNull();
    }

    [Theory]
    [InlineData(TrialBalanceFileBalanceScopeDto.PeriodActivity)]
    [InlineData(TrialBalanceFileBalanceScopeDto.CumulativeBalances)]
    public async Task TrialBalanceFile_MappedAccountMissingFromTheFileIsADifferenceNotAFailure(TrialBalanceFileBalanceScopeDto scope)
    {
        var service = CreateTrialBalanceService();
        await service.UpsertMappingProfileAsync(VendorMapping(VendorAccounts, "approval:external-gl-mapping:tb-file-map"));
        await AcceptAsync(service, TrialBalanceFile(VendorCsv(withCapital: false)) with
        {
            BalanceScope = scope,
            FiscalYearStart = scope == TrialBalanceFileBalanceScopeDto.CumulativeBalances ? new DateOnly(2026, 1, 1) : null
        });

        var reconciliation = await ReconcileFileAsync(service);

        reconciliation.MatchedCount.Should().Be(1);
        reconciliation.MappedAccountCount.Should().Be(1);
        reconciliation.Rows.Single(static row => row.AccountCode == "300").Status
            .Should().Be(AccountingSystemReconciliationStatusDto.MissingExternal);
        reconciliation.Rows.Single(static row => row.AccountCode == "3999").Status
            .Should().Be(AccountingSystemReconciliationStatusDto.MissingMeridian);
    }

    [Fact]
    public async Task TrialBalanceFile_ReceiptRetainsHowTheFileWasRead()
    {
        var service = CreateTrialBalanceService();
        var content = VendorCsv().Replace("account_name", "Description", StringComparison.Ordinal);

        var accepted = await AcceptAsync(service, TrialBalanceFile(content) with
        {
            BalanceScope = TrialBalanceFileBalanceScopeDto.CumulativeBalances,
            FiscalYearStart = new DateOnly(2026, 1, 1),
            RetainedEarningsAccountCode = " 3000 ",
            ColumnMap = new Dictionary<string, string> { ["account_name"] = "Description" }
        });

        accepted.Receipt.FiscalYearStart.Should().Be(new DateOnly(2026, 1, 1));
        accepted.Receipt.RetainedEarningsAccountCode.Should().Be("3000");
        accepted.Receipt.ColumnMap.Should().ContainSingle().Which.Value.Should().Be("Description");
    }
}

public sealed partial class AccountingSystemIntegrationServiceTests
{
    [Fact]
    public async Task ReconciliationEndpoint_ExplainsAMappingItCannotUse()
    {
        await using var app = await CreateAppAsync(UserPermission.AdminMaintenance);
        var client = app.GetTestClient();
        var file = TrialBalanceFile(VendorCsv());
        var preview = await ReadAsync<TrialBalanceFilePreviewDto>(
            await client.PostAsync(UiApiRoutes.AccountingSystemTrialBalanceFilePreview, JsonContent(file)));
        (await client.PostAsync(UiApiRoutes.AccountingSystemTrialBalanceFileAccept,
            JsonContent(new TrialBalanceFileAcceptRequestDto(file, preview.PreviewToken, "controller")))).StatusCode.Should().Be(HttpStatusCode.OK);
        // Two Meridian accounts paired with one external account: the comparison would count it twice.
        (await client.PostAsync(UiApiRoutes.AccountingSystemMappingProfiles, JsonContent(VendorMapping(
            new Dictionary<string, string> { ["100"] = "gl-cash", ["300"] = "gl-cash" },
            "approval:external-gl-mapping:tb-file-map")))).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await client.GetAsync(
            $"{UiApiRoutes.AccountingSystemReconciliationLatest}?providerId=trial-balance-file&fundProfileId=default-fund&ledgerBookId={ExternalGlLedgerBookId:D}");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("one-to-one");
        (await client.GetAsync($"{UiApiRoutes.AccountingSystemReconciliationLatest}?providerId=no-such-provider"))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task TrialBalanceFileEndpoints_ExportPreviewAcceptAndListUnderTheSessionScope()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageFundStructure);
        var client = app.GetTestClient();

        var exportResponse = await client.PostAsync(UiApiRoutes.AccountingSystemTrialBalanceFileExport, JsonContent(
            new TrialBalanceFileExportRequestDto("default-fund", ExternalGlLedgerBookId, new DateOnly(2026, 1, 1),
                new DateOnly(2026, 1, 31), TrialBalanceFileBalanceScopeDto.PeriodActivity)));
        exportResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var export = await ReadAsync<TrialBalanceFileExportDto>(exportResponse);

        var file = TrialBalanceFile(export.Content) with { TenantId = "spoofed-tenant", CompanyId = "spoofed-company" };
        var previewResponse = await client.PostAsync(UiApiRoutes.AccountingSystemTrialBalanceFilePreview, JsonContent(file));
        previewResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var preview = await ReadAsync<TrialBalanceFilePreviewDto>(previewResponse);
        preview.CanAccept.Should().BeTrue();

        var acceptResponse = await client.PostAsync(UiApiRoutes.AccountingSystemTrialBalanceFileAccept,
            JsonContent(new TrialBalanceFileAcceptRequestDto(file, preview.PreviewToken, "spoofed-actor")));
        acceptResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var accepted = await ReadAsync<TrialBalanceFileAcceptResultDto>(acceptResponse);
        accepted.Receipt.TenantId.Should().Be("company-alpha");
        accepted.Receipt.CompanyId.Should().Be("company-alpha");
        accepted.Receipt.Actor.Should().Be("controller.admin");

        var staleResponse = await client.PostAsync(UiApiRoutes.AccountingSystemTrialBalanceFileAccept,
            JsonContent(new TrialBalanceFileAcceptRequestDto(file with { SourceSystem = "other" }, preview.PreviewToken, "controller")));
        staleResponse.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var receiptsResponse = await client.GetAsync(
            $"{UiApiRoutes.AccountingSystemTrialBalanceFileReceipts}?fundProfileId=default-fund&ledgerBookId={ExternalGlLedgerBookId:D}");
        receiptsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadAsync<TrialBalanceFileReceiptDto[]>(receiptsResponse)).Should().ContainSingle();
    }
}
