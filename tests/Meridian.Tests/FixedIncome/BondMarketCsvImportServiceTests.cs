using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Application.FixedIncome;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Integrity;
using Meridian.Identity.Auth;
using Meridian.Instruments.FixedIncome;
using Meridian.Storage.SecurityMaster;
using Meridian.Tests.Ui;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.FixedIncome;

/// <summary>
/// A pricing vendor Meridian has no connector for delivers a file of bond marks, fixings, factors and
/// ratings. Expected fractions were worked by hand: a 4.31 percent fixing is 0.0431.
/// </summary>
[Trait("Category", "Unit")]
public sealed class BondMarketCsvImportServiceTests : IDisposable
{
    private const string Tenant = "tenant-a";
    private const string Bond = "3f2504e0-4f89-41d3-9a0c-0305e82c3301";
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 18, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-bond-csv-" + Guid.NewGuid().ToString("N"));
    private readonly Clock _clock = new(Now);

    private const string VendorFile =
        "kind,seriesKey,economicDate,unit,value,securityId,currency,rating,ratingAgency,quoteCategory,priceBasis,settlementDate\n"
        + "Quote,ACME-EVAL,2026-11-30,PercentOfPar,99.875," + Bond + ",USD,,,EvaluatedValuation,Clean,2026-12-02\n"
        + "Fixing,SOFR,2026-11-27,Percent,4.31,,USD,,,,,\n"
        + "PrincipalFactor,ACME-FACTOR,2026-11-25,PrincipalFactor,0.84215," + Bond + ",,,,,,\n"
        + "CreditRating,ACME-RATING,2026-11-30,Rating,," + Bond + ",,BBB+,Acme Ratings,,,\n";

    private BondMarketDataService Data => new(new FileBondMarketDataStore(_root), _clock);
    private BondMarketCsvImportService Service => new(Data, _clock);

    private static BondMarketCsvImportRequest File(string csv, bool commit = false, string reference = "acme-eod-2026-11-30.csv")
        => new(csv, "acme-pricing", "Acme Pricing end-of-day file", reference, commit);

    [Fact]
    public async Task Preview_SaysWhatWouldBeRetained_AndRetainsNothing()
    {
        var preview = await Service.ImportAsync(Tenant, "operator", File(VendorFile));

        preview.Accepted.Should().BeTrue();
        preview.Committed.Should().BeFalse();
        (preview.Rows, preview.NewCount, preview.CorrectionCount, preview.AlreadyRetainedCount, preview.AppendedCount).Should().Be((4, 4, 0, 0, 0));
        preview.FileSha256.Should().Be(Sha256Digest.ComputeUtf8(VendorFile));
        preview.PreviewRows.Select(static r => (r.Row, r.Kind, r.Status)).Should().Equal(
            (2, BondMarketObservationKind.Quote, BondMarketCsvRowStatus.New),
            (3, BondMarketObservationKind.Fixing, BondMarketCsvRowStatus.New),
            (4, BondMarketObservationKind.PrincipalFactor, BondMarketCsvRowStatus.New),
            (5, BondMarketObservationKind.CreditRating, BondMarketCsvRowStatus.New));
        preview.PreviewRows[3].Value.Should().BeNull("a rating has no numeric value and none is fabricated");
        preview.PreviewRows[3].Rating.Should().Be("BBB+");
        preview.Warnings.Should().ContainSingle().Which.Message.Should().Contain("no observationKey column");
        (await Data.QueryAsync(Tenant, new(IncludeSuperseded: true))).Should().BeEmpty("a preview writes nothing");
    }

    [Fact]
    public async Task Commit_RetainsEveryRowWithTheFileAsItsEvidence_AndTheBondWorkflowReadsTheFixing()
    {
        var result = await Service.ImportAsync(Tenant, "operator", File(VendorFile, commit: true));

        (result.Accepted, result.Committed, result.AppendedCount).Should().Be((true, true, 4));
        var retained = await Data.QueryAsync(Tenant, new());
        retained.Should().HaveCount(4).And.OnlyContain(row => row.Input.ProviderId == "acme-pricing"
            && row.Input.SourceEvidenceSha256 == Sha256Digest.ComputeUtf8(VendorFile)
            && row.Input.EvidenceReference == "acme-eod-2026-11-30.csv" && row.RecordedBy == "operator" && row.RecordedAtUtc == Now);
        var quote = retained.Single(static row => row.Input.Kind == BondMarketObservationKind.Quote).Input;
        quote.Value.Should().Be(99.875m);
        quote.Quote.Should().BeEquivalentTo(new BondMarketQuoteDetails(BondQuoteCategory.EvaluatedValuation, BondQuotePriceBasis.Clean, new DateOnly(2026, 12, 2)));
        quote.ObservationKey.Should().Be($"csv:Quote:ACME-EVAL:{Bond}:2026-11-30:EvaluatedValuation:Clean");

        var workflow = new BondMarketWorkflowObservationSource(Data, static () => Tenant);
        var fixing = (await workflow.GetAsync("SOFR", new DateOnly(2026, 11, 27), new DateOnly(2026, 11, 27), Now)).Single();
        fixing.Value.Should().Be(0.0431m, "4.31 percent is 0.0431 as an annual fraction");
        (await workflow.GetAsync("SOFR", new DateOnly(2026, 11, 28), new DateOnly(2026, 11, 30), Now))
            .Should().BeEmpty("a date the file did not state is not filled from the day before");
    }

    [Fact]
    public async Task SameFileAgain_StoresNothing_AndTheSameFactsInALaterFileAreNotANewObservation()
    {
        await Service.ImportAsync(Tenant, "operator", File(VendorFile, commit: true));
        _clock.Now = Now.AddHours(1);

        var again = await Service.ImportAsync(Tenant, "second-operator", File(VendorFile, commit: true));
        var relabelled = await Service.ImportAsync(Tenant, "second-operator",
            File(VendorFile + "\n", commit: true, reference: "acme-eod-2026-11-30-resend.csv"));

        foreach (var result in new[] { again, relabelled })
        {
            (result.Accepted, result.Committed, result.NewCount, result.AlreadyRetainedCount, result.AppendedCount).Should().Be((true, true, 0, 4, 0));
            result.Warnings.Should().Contain(w => w.Message.Contains("4 row(s) repeat observations already retained"));
        }
        var retained = await Data.QueryAsync(Tenant, new(IncludeSuperseded: true));
        retained.Should().HaveCount(4).And.OnlyContain(static row => row.RecordedBy == "operator", "the first delivery stays the evidence");
    }

    [Fact]
    public async Task ChangedValueAtTheSameRevision_RefusesTheWholeFile_AndAHigherRevisionIsACorrectionThatKeepsHistory()
    {
        await Service.ImportAsync(Tenant, "operator", File(VendorFile, commit: true));
        const string header = "kind,seriesKey,economicDate,unit,value,currency,revision\n";

        var silent = await Service.ImportAsync(Tenant, "operator",
            File(header + "Fixing,SOFR,2026-11-27,Percent,4.33,USD,1\nFixing,SOFR,2026-11-26,Percent,4.30,USD,1\n", commit: true));

        silent.Accepted.Should().BeFalse();
        silent.Committed.Should().BeFalse();
        silent.Errors.Should().ContainSingle().Which.Should().Match<BondMarketCsvIssueDto>(e => e.Row == 2
            && e.Message.Contains("already retained with different facts") && e.Message.Contains("4.31 Percent") && e.Message.Contains("give revision 2"));
        (await Data.QueryAsync(Tenant, new(Kind: BondMarketObservationKind.Fixing, IncludeSuperseded: true)))
            .Should().ContainSingle("the acceptable row of a refused file is not stored either").Which.Input.Value.Should().Be(4.31m);

        _clock.Now = Now.AddHours(2);
        var corrected = await Service.ImportAsync(Tenant, "operator", File(header + "Fixing,SOFR,2026-11-27,Percent,4.33,USD,2\n", commit: true));

        (corrected.Accepted, corrected.CorrectionCount, corrected.AppendedCount).Should().Be((true, 1, 1));
        (await Data.QueryAsync(Tenant, new(SeriesKey: "SOFR"))).Should().ContainSingle().Which.Input.Value.Should().Be(4.33m);
        (await Data.QueryAsync(Tenant, new(SeriesKey: "SOFR", KnownAtUtc: Now.AddHours(1)))).Should().ContainSingle()
            .Which.Input.Value.Should().Be(4.31m, "what was known before the correction stays reproducible");

        var stale = await Service.ImportAsync(Tenant, "operator", File(header + "Fixing,SOFR,2026-11-27,Percent,4.35,USD,1\n", commit: true));
        stale.Errors.Should().ContainSingle().Which.Message.Should().Contain("give revision 3");
        var reshaped = await Service.ImportAsync(Tenant, "operator", File(
            "observationKey,kind,seriesKey,economicDate,unit,value,currency,revision\n"
            + "csv:Fixing:SOFR:-:2026-11-27,Fixing,SOFR,2026-11-26,Percent,4.35,USD,3\n", commit: true));
        reshaped.Errors.Should().ContainSingle().Which.Message.Should().Contain("A correction keeps its kind, series, security and date");
    }

    [Theory]
    [InlineData("Quote,ACME-EVAL,2026-11-30,PercentOfPar,\"99,875\"", "not a plain number")]
    [InlineData("Quote,ACME-EVAL,2026-11-30,PercentOfPar,1e2", "not a plain number")]
    [InlineData("Quote,ACME-EVAL,2026-11-30,PercentOfPar,", "A missing value is not zero")]
    [InlineData("Quote,ACME-EVAL,30/11/2026,PercentOfPar,99.875", "must be written as YYYY-MM-DD")]
    [InlineData("Quote,ACME-EVAL,2026-11-30,,99.875", "does not infer a unit")]
    [InlineData("Quote,ACME-EVAL,2026-11-30,Price,99.875", "is not one of")]
    [InlineData("Mark,ACME-EVAL,2026-11-30,PercentOfPar,99.875", "is not one of")]
    [InlineData("Fixing,SOFR,2026-11-27,PercentOfPar,4.31", "explicit annual-fraction or percent units")]
    [InlineData("Fixing,SOFR,2026-12-15,Percent,4.31", "Future index/factor values are forecasts")]
    public async Task UnreadableOrAmbiguousCell_RefusesTheWholeFile_NamingTheRow(string badRow, string reason)
    {
        var quoteTail = badRow.StartsWith("Fixing", StringComparison.Ordinal) ? ",,USD,,," : "," + Bond + ",USD,EvaluatedValuation,Clean,2026-12-02";
        var csv = "kind,seriesKey,economicDate,unit,value,securityId,currency,quoteCategory,priceBasis,settlementDate\n"
            + "Quote,ACME-EVAL,2026-11-28,PercentOfPar,99.5," + Bond + ",USD,EvaluatedValuation,Clean,2026-12-01\n"
            + badRow + quoteTail + "\n";

        var result = await Service.ImportAsync(Tenant, "operator", File(csv, commit: true));

        result.Accepted.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Row == 3 && e.Message.Contains(reason));
        result.PreviewRows.Should().BeEmpty();
        (await Data.QueryAsync(Tenant, new(IncludeSuperseded: true))).Should().BeEmpty("one refused row refuses the file");
    }

    [Fact]
    public void FileLongerThanOneImportCanRead_IsRefusedWhole_AndNeverReadAsItsFirstPart()
    {
        const string header = "kind,seriesKey,economicDate,unit,value,currency,observationKey\n";
        string Rows(int count, string separator) => string.Concat(Enumerable.Range(0, count)
            .Select(i => $"Fixing,SOFR,2026-11-27,Percent,4.31,USD,k{i}{separator}"));

        BondMarketCsvImportService.Read(File(header + Rows(BondMarketCsvImportService.MaxRows, "\n")), Now)
            .Rows.Should().HaveCount(BondMarketCsvImportService.MaxRows, "the stated limit is itself accepted");
        BondMarketCsvImportService.Read(File(header + Rows(BondMarketCsvImportService.MaxRows + 1, "\n")), Now)
            .Errors.Should().ContainSingle().Which.Message.Should().Contain("more than the 10,000 observations");
        // Blank lines between rows used to fill the line bound first, so the tail was dropped and the rest accepted.
        var spaced = BondMarketCsvImportService.Read(File(header + Rows(BondMarketCsvImportService.MaxRows + 5, "\n\n\n")), Now);
        spaced.Rows.Should().BeEmpty();
        spaced.Errors.Should().ContainSingle().Which.Message.Should().Contain("more lines than one import can read");
        BondMarketCsvImportService.Read(File(header + Rows(20, "\n\n\n")), Now).Rows.Should().HaveCount(20, "blank lines in a small file are harmless");
    }

    [Fact]
    public async Task SameNumberWrittenWithTrailingZeros_IsTheSameFact_AndAStoredRowSinceCorrectedIsSaid()
    {
        const string header = "kind,seriesKey,economicDate,unit,value,currency,revision\n";
        await Service.ImportAsync(Tenant, "operator", File(header + "Fixing,SOFR,2026-11-27,Percent,4.31,USD,1\n", commit: true));

        var padded = await Service.ImportAsync(Tenant, "operator", File(header + "Fixing,SOFR,2026-11-27,Percent,4.310,USD,1\n", commit: true));

        (padded.Accepted, padded.AlreadyRetainedCount, padded.AppendedCount).Should().Be((true, 1, 0), "4.310 is 4.31, not a correction");

        _clock.Now = Now.AddHours(1);
        await Service.ImportAsync(Tenant, "operator", File(header + "Fixing,SOFR,2026-11-27,Percent,4.33,USD,3\n", commit: true));
        var old = await Service.ImportAsync(Tenant, "operator", File(header + "Fixing,SOFR,2026-11-27,Percent,4.31,USD,1\n"));
        old.Warnings.Should().Contain(w => w.Row == 2 && w.Message.Contains("has since been corrected by revision 3") && w.Message.Contains("4.33 Percent"));
        var between = await Service.ImportAsync(Tenant, "operator", File(header + "Fixing,SOFR,2026-11-27,Percent,4.32,USD,2\n", commit: true));
        between.Errors.Should().ContainSingle().Which.Message.Should().Contain("already retained at revision 3").And.Contain("revision 4 or higher");
        (await Data.QueryAsync(Tenant, new(SeriesKey: "SOFR"))).Should().ContainSingle().Which.Input.Value.Should().Be(4.33m);
    }

    [Fact]
    public async Task StoreThatNamesAnotherFileThanTheOneChecked_StoresNothing()
    {
        var check = await Service.ImportAsync(Tenant, "operator", File(VendorFile));

        var swapped = await Service.ImportAsync(Tenant, "operator",
            File(VendorFile.Replace("99.875", "89.875"), commit: true) with { ExpectedFileSha256 = check.FileSha256 });
        swapped.Accepted.Should().BeFalse();
        swapped.Errors.Should().ContainSingle().Which.Message.Should().Contain("not the file that was checked");
        (await Data.QueryAsync(Tenant, new(IncludeSuperseded: true))).Should().BeEmpty();

        var stored = await Service.ImportAsync(Tenant, "operator", File(VendorFile, commit: true) with { ExpectedFileSha256 = check.FileSha256!.ToUpperInvariant() });
        (stored.Committed, stored.AppendedCount).Should().Be((true, 4));
    }

    [Theory]
    [InlineData("+1", "PercentOfPar")]
    [InlineData("Quote", "\"PercentOfPar, CurrencyPerUnit\"")]
    [InlineData("0", "PercentOfPar")]
    public void KindOrUnitThatIsNotExactlyOneName_IsRefused(string kind, string unit)
    {
        var read = BondMarketCsvImportService.Read(File("kind,seriesKey,economicDate,unit,value\n" + $"{kind},ACME,2026-11-27,{unit},99.5\n"), Now);

        read.Errors.Should().Contain(e => e.Row == 2 && e.Message.Contains("is not one of"));
    }

    [Fact]
    public async Task QuoteWithoutItsBasis_IsRefused_AndAPriceIsNeverAssumedClean()
    {
        var csv = "kind,seriesKey,economicDate,unit,value,securityId,currency,quoteCategory,settlementDate\n"
            + "Quote,ACME-EVAL,2026-11-30,PercentOfPar,99.875," + Bond + ",USD,EvaluatedValuation,2026-12-02\n";

        var result = await Service.ImportAsync(Tenant, "operator", File(csv));

        result.Errors.Should().ContainSingle().Which.Message.Should().Contain("priceBasis: Clean or Dirty");
    }

    [Theory]
    [InlineData("kind;seriesKey;economicDate;unit;value\nFixing;SOFR;2026-11-27;Percent;4.31\n", "separated by semicolons")]
    [InlineData("kind,seriesKey,economicDate,unit,value,price\nFixing,SOFR,2026-11-27,Percent,4.31,1\n", "Column 'price' is not recognized")]
    [InlineData("kind,seriesKey,economicDate,value\nFixing,SOFR,2026-11-27,4.31\n", "Column unit is required")]
    [InlineData("kind,seriesKey,economicDate,unit,value\n", "no observations")]
    [InlineData("kind,seriesKey,economicDate,unit,value\nFixing,SOFR,2026-11-27,Percent\n", "has 4 fields but the header has 5")]
    [InlineData("kind,seriesKey,economicDate,unit,value,currency\nFixing,SOFR,2026-11-27,Percent,4.31,USD\nFixing,SOFR,2026-11-27,Percent,4.32,USD\n", "already stated on row 2")]
    [InlineData("kind,seriesKey,economicDate,unit,value,quoteCategory\nFixing,SOFR,2026-11-27,Percent,4.31,IndicativeQuote\n", "describes a quote")]
    public void MalformedFile_IsRefusedBeforeAnythingRetainedIsConsulted(string csv, string reason)
    {
        var read = BondMarketCsvImportService.Read(File(csv), Now);

        read.Rows.Should().BeEmpty();
        read.Errors.Should().Contain(e => e.Message.Contains(reason));
    }

    [Theory]
    [InlineData("Acme Pricing", "name", "ref", "State the source's identifier")]
    [InlineData("acme-pricing", " ", "ref", "State the source's name")]
    [InlineData("acme-pricing", "name", "", "State where the file came from")]
    public void FileWithoutAStatedSource_IsRefused(string provider, string name, string reference, string reason)
    {
        var read = BondMarketCsvImportService.Read(new(VendorFile, provider, name, reference), Now);

        read.Errors.Should().Contain(e => e.Row == null && e.Message.Contains(reason));
    }

    [Fact]
    public async Task TwoSourcesThatDisagree_AreBothRetained_AndTheWorkflowStillDemandsASelection()
    {
        const string header = "kind,seriesKey,economicDate,unit,value,currency\n";
        await Service.ImportAsync(Tenant, "operator", File(header + "Fixing,SOFR,2026-11-27,Percent,4.31,USD\n", commit: true));
        var other = await Service.ImportAsync(Tenant, "operator",
            new(header + "Fixing,SOFR,2026-11-27,Percent,4.32,USD\n", "other-vendor", "Other vendor file", "other.csv", Commit: true));

        other.NewCount.Should().Be(1, "another source's observation is not a correction of this one");
        var workflow = new BondMarketWorkflowObservationSource(Data, static () => Tenant);
        var read = () => workflow.GetAsync("SOFR", new DateOnly(2026, 11, 27), new DateOnly(2026, 11, 27), Now);
        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*require source selection*");
    }

    [Fact]
    public async Task AnotherTenantsFile_IsNeitherSeenNorCountedAsRetained()
    {
        await Service.ImportAsync("tenant-b", "operator", File(VendorFile, commit: true));

        var preview = await Service.ImportAsync(Tenant, "operator", File(VendorFile));

        (preview.NewCount, preview.AlreadyRetainedCount).Should().Be((4, 0));
    }

    [Fact]
    public async Task Route_PreviewsThenCommits_AndAReaderWithoutChangeRightsIsRefused()
    {
        await using var app = await AppAsync(UserPermission.ViewSecurityMaster | UserPermission.ModifySecurityMaster);
        var client = app.GetTestClient();
        var transport = BondWorkflowEndpointsTests.Transport;
        const string route = "/api/reference-data/bonds/market-observations/csv";

        using var previewed = await client.PostAsJsonAsync(route, File(VendorFile), transport);
        previewed.StatusCode.Should().Be(HttpStatusCode.OK, await previewed.Content.ReadAsStringAsync());
        (await previewed.Content.ReadFromJsonAsync<BondMarketCsvImportResult>(transport))!.Committed.Should().BeFalse();
        (await Data.QueryAsync("tenant", new())).Should().BeEmpty();

        using var committed = await client.PostAsJsonAsync(route, File(VendorFile, commit: true), transport);
        var result = (await committed.Content.ReadFromJsonAsync<BondMarketCsvImportResult>(transport))!;
        (result.Committed, result.AppendedCount).Should().Be((true, 4));
        (await Data.QueryAsync("tenant", new())).Should().HaveCount(4).And.OnlyContain(static row => row.RecordedBy == "operator");

        using var refused = await client.PostAsJsonAsync(route, File("kind,seriesKey\nFixing,SOFR\n", commit: true), transport);
        refused.StatusCode.Should().Be(HttpStatusCode.OK, "a refused file is an answer, with its problems listed");
        (await refused.Content.ReadFromJsonAsync<BondMarketCsvImportResult>(transport))!.Accepted.Should().BeFalse();

        await using var readOnly = await AppAsync(UserPermission.ViewSecurityMaster);
        using var forbidden = await readOnly.GetTestClient().PostAsJsonAsync(route, File(VendorFile, commit: true), transport);
        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Data.QueryAsync("tenant", new())).Should().HaveCount(4, "a refused caller stores nothing");
    }

    private async Task<WebApplication> AppAsync(UserPermission permissions)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(Service);
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "operator";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant";
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "tenant";
            await next();
        });
        app.MapBondWorkflowEndpoints();
        await app.StartAsync();
        return app;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
