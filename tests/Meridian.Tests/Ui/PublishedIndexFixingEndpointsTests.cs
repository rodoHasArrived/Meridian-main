using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.ReferenceRates;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

/// <summary>
/// Loan index fixings compared with a publisher and recorded from it. The publisher is a synthetic
/// source; the fixing store and scheduled reset are the in-memory direct-lending service.
/// </summary>
[Collection("Sequential")]
public sealed class PublishedIndexFixingEndpointsTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static readonly DateOnly Origination = new(2026, 1, 15);
    private static readonly DateOnly Jan12 = new(2026, 1, 12);
    private static readonly DateOnly Jan13 = new(2026, 1, 13);
    private static readonly DateOnly Jan14 = new(2026, 1, 14);
    private static readonly DateOnly Jan16 = new(2026, 1, 16);
    private const UserPermission Manage = UserPermission.ViewDirectLending | UserPermission.ManageDirectLending;

    [Fact]
    public async Task Review_SetsRecordedFixingsBesideThePublisher_WithoutWritingAnything()
    {
        var publisher = new SyntheticPublisher(Fixing(Jan12, 4.31m), Fixing(Jan13, 4.30m), Fixing(Jan14, 4.29m));
        await using var app = await CreateAppAsync(Manage, publisher);
        var client = app.GetTestClient();
        await RecordManuallyAsync(client, Jan12, 4.31m);
        await RecordManuallyAsync(client, Jan13, 4.35m);
        await RecordManuallyAsync(client, Jan16, 4.20m);

        var review = await client.GetFromJsonAsync<PublishedIndexFixingReviewDto>(
            "/api/loans/index-fixings/published?index=sofr&provider=nyfed&from=2026-01-12&to=2026-01-16", Json);

        review!.SeriesId.Should().Be("SOFR");
        review.SeriesDiffersFromIndexName.Should().BeFalse();
        review.Rows.Select(static row => (row.ObservationDate, row.Status)).Should().Equal(
            (Jan12, PublishedIndexFixingStatus.Agrees),
            (Jan13, PublishedIndexFixingStatus.Differs),
            (Jan14, PublishedIndexFixingStatus.NotRecorded),
            (Jan16, PublishedIndexFixingStatus.RecordedNotPublished));
        var differs = review.Rows[1];
        differs.PublishedRateFraction.Should().Be(0.0430m);
        differs.RecordedRateFraction.Should().Be(0.0435m);
        differs.DifferenceBasisPoints.Should().Be(5m, "4.35% recorded against 4.30% published is five basis points");
        var notRecorded = review.Rows[2];
        notRecorded.RecordedRateFraction.Should().BeNull("nothing recorded is not a recorded zero");
        notRecorded.PublishedOriginalValue.Should().Be("4.29");
        review.Rows[3].PublishedRateFraction.Should().BeNull();
        review.Rows.Should().NotContain(static row => row.ObservationDate == new DateOnly(2026, 1, 15),
            "a date neither side has is not listed and is never filled");
        (review.NotRecordedCount, review.AgreesCount, review.DiffersCount, review.RecordedNotPublishedCount).Should().Be((1, 1, 1, 1));

        var stored = await client.GetFromJsonAsync<List<DirectLendingIndexFixingDto>>("/api/loans/index-fixings?index=SOFR", Json);
        stored!.Should().HaveCount(3, "reading the review records nothing");
    }

    [Fact]
    public async Task Record_WritesOnlyUnrecordedDates_AndLeavesADifferingFixingUnlessNamed()
    {
        var publisher = new SyntheticPublisher(Fixing(Jan12, 4.31m), Fixing(Jan13, 4.30m), Fixing(Jan14, 4.29m));
        await using var app = await CreateAppAsync(Manage, publisher);
        var client = app.GetTestClient();
        await RecordManuallyAsync(client, Jan13, 4.35m);

        var first = await RecordAsync(client, new("SOFR", "nyfed", null, [Jan12, Jan13, Jan14, new DateOnly(2026, 1, 15)]));

        first.Outcomes.Select(static o => (o.ObservationDate, o.Outcome)).Should().Equal(
            (Jan12, RecordPublishedIndexFixingOutcome.Recorded),
            (Jan13, RecordPublishedIndexFixingOutcome.RefusedDiffers),
            (Jan14, RecordPublishedIndexFixingOutcome.Recorded),
            (new DateOnly(2026, 1, 15), RecordPublishedIndexFixingOutcome.NotPublished));
        first.WrittenCount.Should().Be(2);
        var jan12 = first.Outcomes[0].Fixing!;
        jan12.RateFraction.Should().Be(0.0431m);
        jan12.DeclaredRate.Should().Be(DeclaredRate.Percent(4.31m));
        jan12.RecordedBy.Should().Be("integration-user");
        jan12.SourceRef.Should().StartWith("nyfed:SOFR:2026-01-12 = 4.31 Percent");
        first.Outcomes[1].Fixing!.RateFraction.Should().Be(0.0435m, "the differing fixing is untouched");

        var again = await RecordAsync(client, new("SOFR", "nyfed", null, [Jan12, Jan14]));
        again.WrittenCount.Should().Be(0, "recording the same publisher values twice writes nothing");
        again.Outcomes.Should().OnlyContain(static o => o.Outcome == RecordPublishedIndexFixingOutcome.AlreadyAgrees);

        var superseded = await RecordAsync(client, new("SOFR", "nyfed", null, [], [Jan13]));
        superseded.Outcomes.Single().Outcome.Should().Be(RecordPublishedIndexFixingOutcome.Superseded);
        superseded.Outcomes.Single().Fixing!.Revision.Should().Be(2);
        superseded.Outcomes.Single().Fixing!.RateFraction.Should().Be(0.0430m);

        var effective = await client.GetFromJsonAsync<List<DirectLendingIndexFixingDto>>("/api/loans/index-fixings?index=SOFR", Json);
        effective!.Select(static f => (f.ObservationDate, f.RateFraction)).Should().Equal(
            (Jan12, 0.0431m), (Jan13, 0.0430m), (Jan14, 0.0429m));
    }

    [Fact]
    public async Task Record_ReReadsThePublisher_AndAScheduledResetUsesTheRecordedFixing()
    {
        var publisher = new SyntheticPublisher(Fixing(Jan13, 4.30m));
        await using var app = await CreateAppAsync(Manage, publisher);
        var client = app.GetTestClient();
        var loan = await (await client.PostAsJsonAsync("/api/loans", BuildCreateRequest())).Content.ReadFromJsonAsync<LoanContractDetailDto>(Json);
        (await client.PostAsJsonAsync($"/api/loans/{loan!.LoanId}/activate", new ActivateLoanRequest(Origination))).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync($"/api/loans/{loan.LoanId}/drawdowns", new BookDrawdownRequest(500_000m, Origination, Origination, "wire")))
            .EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync($"/api/loans/{loan.LoanId}/rate-resets/scheduled", new ApplyScheduledRateResetRequest(Origination)))
            .StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, "no fixing is recorded yet");

        var recorded = await RecordAsync(client, new("SOFR", "nyfed", null, [Jan13]));
        recorded.WrittenCount.Should().Be(1);
        publisher.Calls.Should().Be(1, "the value is read from the publisher at recording time");

        var reset = await client.PostAsJsonAsync($"/api/loans/{loan.LoanId}/rate-resets/scheduled", new ApplyScheduledRateResetRequest(Origination));
        reset.StatusCode.Should().Be(HttpStatusCode.OK);
        var state = await reset.Content.ReadFromJsonAsync<LoanServicingStateDto>(Json);
        state!.CurrentRateReset!.AllInRate.Should().Be(0.068m, "4.30% published SOFR plus the 250 bp spread");
    }

    [Fact]
    public async Task Record_RequiresManagePermission_AndWritesNothingWhenRefused()
    {
        var publisher = new SyntheticPublisher(Fixing(Jan13, 4.30m));
        await using var app = await CreateAppAsync(UserPermission.ViewDirectLending, publisher);
        var client = app.GetTestClient();

        var response = await client.PostAsJsonAsync("/api/loans/index-fixings/published/record",
            new RecordPublishedIndexFixingsRequest("SOFR", "nyfed", null, [Jan13]), Json);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        publisher.Calls.Should().Be(0);
        (await client.GetFromJsonAsync<List<DirectLendingIndexFixingDto>>("/api/loans/index-fixings?index=SOFR", Json)).Should().BeEmpty();
    }

    [Fact]
    public async Task Record_RefusesASeriesThatIsNotAnObservedRateFixing()
    {
        var publisher = new SyntheticPublisher(Fixing(Jan13, 4.12m) with { Kind = SecurityRateObservationKind.TreasuryConstantMaturityYield });
        await using var app = await CreateAppAsync(Manage, publisher);
        var client = app.GetTestClient();

        var response = await client.PostAsJsonAsync("/api/loans/index-fixings/published/record",
            new RecordPublishedIndexFixingsRequest("SOFR", "nyfed", "DGS10", [Jan13]), Json);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await client.GetFromJsonAsync<List<DirectLendingIndexFixingDto>>("/api/loans/index-fixings?index=SOFR", Json)).Should().BeEmpty();
    }

    [Fact]
    public async Task APublisherThatCannotBeRead_IsAConflict_NotAnEmptyReview()
    {
        var publisher = new SyntheticPublisher { Failure = new HttpRequestException("offline") };
        await using var app = await CreateAppAsync(Manage, publisher);
        var client = app.GetTestClient();

        var review = await client.GetAsync("/api/loans/index-fixings/published?index=SOFR&provider=nyfed&from=2026-01-12&to=2026-01-16");
        var record = await client.PostAsJsonAsync("/api/loans/index-fixings/published/record",
            new RecordPublishedIndexFixingsRequest("SOFR", "nyfed", null, [Jan13]), Json);
        var unknown = await client.GetAsync("/api/loans/index-fixings/published?index=SOFR&provider=nowhere&from=2026-01-12&to=2026-01-16");

        review.StatusCode.Should().Be(HttpStatusCode.Conflict);
        record.StatusCode.Should().Be(HttpStatusCode.Conflict);
        unknown.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await client.GetFromJsonAsync<List<DirectLendingIndexFixingDto>>("/api/loans/index-fixings?index=SOFR", Json)).Should().BeEmpty();
    }

    [Fact]
    public async Task Review_NamesAChosenSeriesThatDiffersFromTheLoanIndex()
    {
        var publisher = new SyntheticPublisher(Fixing(Jan13, 3.70m) with { SeriesId = "SOFR90DAYAVG" });
        await using var app = await CreateAppAsync(Manage, publisher);

        var review = await app.GetTestClient().GetFromJsonAsync<PublishedIndexFixingReviewDto>(
            "/api/loans/index-fixings/published?index=TERM-SOFR&provider=nyfed&series=SOFR90DAYAVG&from=2026-01-13&to=2026-01-13", Json);

        review!.IndexName.Should().Be("TERM-SOFR");
        review.SeriesDiffersFromIndexName.Should().BeTrue();
        review.Notes.Should().Contain(static note => note.Contains("SOFR90DAYAVG"));
    }

    [Fact]
    public async Task Review_TreatsTwoDifferentPublishedValuesForOneDateAsAmbiguous()
    {
        var publisher = new SyntheticPublisher(Fixing(Jan13, 4.30m), Fixing(Jan13, 4.31m), Fixing(Jan13, 4.30m));
        await using var app = await CreateAppAsync(Manage, publisher);
        var client = app.GetTestClient();

        var review = await client.GetFromJsonAsync<PublishedIndexFixingReviewDto>(
            "/api/loans/index-fixings/published?index=SOFR&provider=nyfed&from=2026-01-13&to=2026-01-13", Json);
        var record = await RecordAsync(client, new("SOFR", "nyfed", null, [Jan13]));

        review!.Rows.Single().Status.Should().Be(PublishedIndexFixingStatus.PublishedAmbiguous);
        record.WrittenCount.Should().Be(0);
    }

    private static SecurityRateObservationDto Fixing(DateOnly date, decimal percent) => new(
        "nyfed", "SOFR", percent, percent.ToString(System.Globalization.CultureInfo.InvariantCulture), SecurityRateUnit.Percent, "Percent",
        date, null, null, null, new DateTimeOffset(2026, 1, 20, 12, 0, 0, TimeSpan.Zero),
        "none (publisher value as published)", SecurityRateObservationKind.ObservedFixing, "USD");

    private static async Task RecordManuallyAsync(HttpClient client, DateOnly date, decimal percent) =>
        (await client.PostAsJsonAsync("/api/loans/index-fixings",
            new RecordIndexFixingRequest("SOFR", date, DeclaredRate.Percent(percent), "operator entry"), Json)).EnsureSuccessStatusCode();

    private static async Task<RecordPublishedIndexFixingsResultDto> RecordAsync(HttpClient client, RecordPublishedIndexFixingsRequest request)
    {
        var response = await client.PostAsJsonAsync("/api/loans/index-fixings/published/record", request, Json);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<RecordPublishedIndexFixingsResultDto>(Json))!;
    }

    private static async Task<WebApplication> CreateAppAsync(UserPermission permissions, SyntheticPublisher publisher)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IDirectLendingService, InMemoryDirectLendingService>();
        builder.Services.AddSingleton<ISecurityRateObservationProvider>(publisher);
        builder.Services.AddMutationRateLimiter(forceEnable: false);

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "integration-user";
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "integration-user")], "test-session"));
            context.Items[LoginSessionMiddleware.CurrentUserRoleKey] = UserRole.Admin;
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            await next();
        });
        app.UseRateLimiter();
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        app.MapDirectLendingEndpoints(options);
        app.MapReferenceRateEndpoints(options);
        await app.StartAsync();
        return app;
    }

    private static CreateLoanRequest BuildCreateRequest() =>
        new(
            LoanId: Guid.NewGuid(),
            FacilityName: "Contoso Unitranche",
            Borrower: new BorrowerInfoDto(Guid.NewGuid(), "Contoso Borrower LLC", null),
            EffectiveDate: Origination,
            Terms: new DirectLendingTermsDto(
                OriginationDate: Origination,
                MaturityDate: new DateOnly(2029, 1, 15),
                CommitmentAmount: 1_000_000m,
                BaseCurrency: CurrencyCode.USD,
                RateTypeKind: RateTypeKind.Floating,
                FixedAnnualRate: null,
                InterestIndexName: "SOFR",
                SpreadBps: 250m,
                FloorRate: null,
                CapRate: null,
                DayCountBasis: DayCountBasis.Act360,
                PaymentFrequency: PaymentFrequency.Quarterly,
                AmortizationType: AmortizationType.Bullet,
                CommitmentFeeRate: null,
                DefaultRateSpreadBps: null,
                PrepaymentAllowed: true,
                CovenantsJson: null)
            {
                RateResetSchedule = new FloatingRateResetSchedule(
                    "SOFR", RateResetFrequency.Quarterly, Origination, 2, LookbackDayKind.Business, DeclaredRate.BasisPoints(250m))
            });

    private sealed class SyntheticPublisher(params SecurityRateObservationDto[] observations) : ISecurityRateObservationProvider
    {
        public int Calls { get; private set; }
        public Exception? Failure { get; init; }
        public string Name => "nyfed";

        public Task<IReadOnlyList<SecurityRateObservationDto>> GetRateObservationsAsync(string seriesId, DateOnly? from, DateOnly? to, CancellationToken ct = default)
        {
            Calls++;
            if (Failure is not null)
                throw Failure;
            IReadOnlyList<SecurityRateObservationDto> result = observations
                .Where(o => (from is null || o.ObservationDate >= from) && (to is null || o.ObservationDate <= to))
                .Select(o => o with { SeriesId = seriesId })
                .ToArray();
            return Task.FromResult(result);
        }
    }
}
