using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Ui.Services.Services.Accounting;

namespace Meridian.Ui.Tests.Services;

public sealed class IntercompanyAgreementOverviewClientTests
{
    private static readonly Guid AgreementId = Guid.Parse("5f2d1c3a-0000-4000-8000-000000000001");
    private static readonly Guid BookId = Guid.Parse("5f2d1c3a-0000-4000-8000-000000000002");

    [Fact]
    public void OverviewUrl_UsesSharedRoute_InvariantDate_AndOptionalBook()
    {
        WorkstationIntercompanyAgreementApiClient.BuildAgreementOverviewUrl(AgreementId, new DateOnly(2026, 11, 30), null)
            .Should().Be($"/api/fund-structure/intercompany-agreements/{AgreementId:D}/overview?asOf=2026-11-30");
        WorkstationIntercompanyAgreementApiClient.BuildAgreementOverviewUrl(AgreementId, new DateOnly(2026, 11, 30), BookId)
            .Should().Be($"/api/fund-structure/intercompany-agreements/{AgreementId:D}/overview?asOf=2026-11-30&ledgerBookId={BookId:D}");
    }

    [Fact]
    public void OverviewJson_RoundTripsSectionStates_AsStrings()
    {
        var status = new IntercompanyOverviewSectionStatusDto(IntercompanyOverviewSectionStateDto.NotPermitted, 0, false, "No access.", "/source");
        var book = new IntercompanyAgreementOverviewBookDto(BookId, "fund-a", Guid.NewGuid(), "Lender", "Book A",
            new(status, []), new(status, []), new(status, []), new(status, []), new(status, [], []), new(status, []), new(status, 0, null));
        var header = new IntercompanyAgreementOverviewHeaderDto(AgreementId, 1, "IC-1", "Synthetic", Guid.NewGuid(), "Lender",
            Guid.NewGuid(), "Borrower", IntercompanyAgreementTypeDto.Loan, "USD", new DateOnly(2026, 11, 30),
            IntercompanyAgreementStatusDto.Active, 1, 1, null, null, null, null, null, []);
        var overview = new IntercompanyAgreementOverviewDto(header, [], [book], false, DateTimeOffset.UnixEpoch, []);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { NumberHandling = JsonNumberHandling.AllowReadingFromString };
        var context = new IntercompanyAgreementOverviewJsonContext(options);

        var json = JsonSerializer.Serialize(overview, context.IntercompanyAgreementOverviewDto);
        var decoded = JsonSerializer.Deserialize(json, context.IntercompanyAgreementOverviewDto);

        json.Should().Contain("\"state\":\"NotPermitted\"");
        decoded!.Books.Single().Proposals.Status.Should().Be(status);
    }
}
