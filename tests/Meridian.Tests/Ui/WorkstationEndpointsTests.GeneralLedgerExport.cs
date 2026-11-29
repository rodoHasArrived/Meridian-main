using System.Net;
using FluentAssertions;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.SecurityMaster;
using System.Text.Json;
using Meridian.Identity.Auth;
using Meridian.Storage.Ledger;
using Meridian.Tests.Storage;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task GeneralLedgerExport_ApprovedHistoricalInputsReachSymbolReportThroughHttp()
    {
        var (book, snapshot, marks) = GeneralLedgerSymbolPnlTests.CreateGoldenCase();
        var store = Substitute.For<ILedgerJournalStore, ILedgerOpenPositionReportingSnapshotSource>();
        store.GetLedgerBookAsync(book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(book);
        var source = ((ILedgerOpenPositionReportingSnapshotSource)store);
        source.CaptureOpenPositionReportingSnapshotAsync(Arg.Is<LedgerJournalEntryQuery>(query =>
                query.LedgerBookId == book.LedgerBookId && query.PeriodId == snapshot.Period!.PeriodId), snapshot.Period!.PeriodId,
            Arg.Any<CancellationToken>()).Returns(snapshot);
        var owners = Substitute.For<IFundProfileTenancyRegistry>();
        owners.ResolveAsync(book.FundProfileId, Arg.Any<CancellationToken>())
            .Returns(new FundProfileOwnership(book.FundProfileId, "tenant-alpha", "company-alpha"));
        var pricing = Substitute.For<ISecurityMasterPricingService>();
        pricing.GetClosePriceSetsAsync(book.FundStructureNodeId.ToString("D"), book.LedgerBookId.ToString("D"),
            snapshot.Period.EndDate, Arg.Any<CancellationToken>()).Returns([marks.ClosePrices]);
        var securities = Substitute.For<ISecurityMasterQueryService>();
        securities.GetByIdAsOfAsync(marks.Securities[0].SecurityId, marks.ClosePrices.Snapshot.EvaluatedAsOf,
            Arg.Any<CancellationToken>()).Returns(marks.Securities[0]);
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(store);
            services.AddSingleton(owners);
            services.AddSingleton(pricing);
            services.AddSingleton(securities);
        }, currentUserPermissions: UserPermission.ViewLedgerReports | UserPermission.ExportData | UserPermission.ViewSecurityMaster,
            currentUserTenantId: "tenant-alpha", currentUserCompanyId: "company-alpha", mapLedgerApi: true);

        using var response = await app.GetTestClient().GetAsync(GeneralLedgerExportRoute(book.LedgerBookId, snapshot.Period.PeriodId));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var files = GeneralLedgerExportTests.ReadZip(await response.Content.ReadAsByteArrayAsync());
        using var json = JsonDocument.Parse(files["symbol-pnl.v1.json"]);
        var row = json.RootElement.GetProperty("rows")[0];
        row.GetProperty("unrealizedAvailability").GetString().Should().Be("Available");
        decimal.Parse(row.GetProperty("unrealizedGainLoss").GetString()!).Should().Be(37.5m);
        decimal.Parse(row.GetProperty("bookRealizedGainLoss").GetString()!).Should().Be(50m);
    }

    [Fact]
    public async Task GeneralLedgerExport_CapturesExactBookPeriodOnceAndDownloadsOnePackage()
    {
        var (book, snapshot) = GeneralLedgerExportTestData.Create();
        var store = Substitute.For<ILedgerJournalStore, ILedgerReportingSnapshotSource>();
        store.GetLedgerBookAsync(book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(book);
        var source = ((ILedgerReportingSnapshotSource)store);
        source.CaptureReportingSnapshotAsync(Arg.Is<LedgerJournalEntryQuery>(query =>
                query.LedgerBookId == book.LedgerBookId && query.PeriodId == snapshot.Period!.PeriodId), snapshot.Period!.PeriodId,
            Arg.Any<CancellationToken>()).Returns(snapshot);
        var owners = Substitute.For<IFundProfileTenancyRegistry>();
        owners.ResolveAsync(book.FundProfileId, Arg.Any<CancellationToken>())
            .Returns(new FundProfileOwnership(book.FundProfileId, "tenant-alpha", "company-alpha"));
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(store);
            services.AddSingleton(owners);
        }, currentUserPermissions: UserPermission.ViewLedgerReports | UserPermission.ExportData, currentUserTenantId: "tenant-alpha",
            currentUserCompanyId: "company-alpha", mapLedgerApi: true);

        using var response = await app.GetTestClient().GetAsync(GeneralLedgerExportRoute(book.LedgerBookId, snapshot.Period!.PeriodId));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/zip");
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        GeneralLedgerExportTests.ReadZip(await response.Content.ReadAsByteArrayAsync()).Should().HaveCount(6);
        _ = source.Received(1).CaptureReportingSnapshotAsync(Arg.Any<LedgerJournalEntryQuery>(),
            snapshot.Period.PeriodId, Arg.Any<CancellationToken>());
        _ = store.DidNotReceive().QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("tenant-foreign", "company-alpha")]
    [InlineData("tenant-alpha", "company-foreign")]
    public async Task GeneralLedgerExport_ForeignOwnerRefusesBeforeCapturingFinancialRows(string ownerTenant, string ownerCompany)
    {
        var (book, snapshot) = GeneralLedgerExportTestData.Create();
        var store = Substitute.For<ILedgerJournalStore, ILedgerReportingSnapshotSource>();
        store.GetLedgerBookAsync(book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(book);
        var source = ((ILedgerReportingSnapshotSource)store);
        var owners = Substitute.For<IFundProfileTenancyRegistry>();
        owners.ResolveAsync(book.FundProfileId, Arg.Any<CancellationToken>())
            .Returns(new FundProfileOwnership(book.FundProfileId, ownerTenant, ownerCompany));
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(store);
            services.AddSingleton(owners);
        }, currentUserPermissions: UserPermission.ViewLedgerReports | UserPermission.ExportData, currentUserTenantId: "tenant-alpha",
            currentUserCompanyId: "company-alpha", mapLedgerApi: true);

        using var response = await app.GetTestClient().GetAsync(GeneralLedgerExportRoute(book.LedgerBookId, snapshot.Period!.PeriodId));
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _ = source.DidNotReceive().CaptureReportingSnapshotAsync(Arg.Any<LedgerJournalEntryQuery>(),
            Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GeneralLedgerExport_MissingLedgerPermissionRefusesBeforeStoreAccess()
    {
        var store = Substitute.For<ILedgerJournalStore, ILedgerReportingSnapshotSource>();
        await using var app = await CreateAppAsync(services => services.AddSingleton(store),
            currentUserPermissions: UserPermission.ViewMarketData | UserPermission.ExportData, currentUserTenantId: "tenant-alpha",
            currentUserCompanyId: "company-alpha", mapLedgerApi: true);
        using var response = await app.GetTestClient().GetAsync(GeneralLedgerExportRoute(Guid.NewGuid(), Guid.NewGuid()));
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        store.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task GeneralLedgerExport_MissingExportPermissionRefusesBeforeStoreAccess()
    {
        var store = Substitute.For<ILedgerJournalStore, ILedgerReportingSnapshotSource>();
        await using var app = await CreateAppAsync(services => services.AddSingleton(store),
            currentUserPermissions: UserPermission.ViewLedgerReports, currentUserTenantId: "tenant-alpha",
            currentUserCompanyId: "company-alpha", mapLedgerApi: true);
        using var response = await app.GetTestClient().GetAsync(GeneralLedgerExportRoute(Guid.NewGuid(), Guid.NewGuid()));
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        store.ReceivedCalls().Should().BeEmpty();
    }

    private static string GeneralLedgerExportRoute(Guid bookId, Guid periodId)
        => $"/api/ledger/books/{bookId:D}/periods/{periodId:D}/exports/general-ledger";
}
