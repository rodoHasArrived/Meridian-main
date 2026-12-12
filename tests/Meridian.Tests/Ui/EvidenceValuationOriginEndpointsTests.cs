using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Tests.TestHelpers;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Evidence;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>Public uploads cannot claim the authority reserved for server-retained bond calculations.</summary>
public sealed class EvidenceValuationOriginEndpointsTests
{
    private static readonly JsonSerializerOptions Transport = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter() } };

    [Theory]
    [InlineData("Meridian.AssetPositionValuation", "upload")]
    [InlineData(" meridian.assetpositionvaluation ", "upload")]
    [InlineData("synthetic-document-source", "asset-position-valuation")]
    [InlineData("synthetic-document-source", " ASSET-POSITION-VALUATION ")]
    public async Task PublicEvidenceIntake_ReservedValuationOrigin_IsRejectedBeforeExtractionOrStorage(string source, string channel)
    {
        var store = Substitute.For<IEvidenceArtifactStore>();
        var extractor = Substitute.For<IEvidenceDocumentExtractor>();
        await using var app = await SharedEndpointGraph.CreateAsync(
            "evidence:reserved-position-valuation-origin",
            static () => WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development }),
            services => { services.AddSingleton(store); services.AddSingleton(extractor); },
            context =>
            {
                context.Items[LoginSessionMiddleware.CurrentUserKey] = "synthetic-document-uploader";
                context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = UserPermission.ManageReporting;
                context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "synthetic-valuation-tenant";
                context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "synthetic-valuation-company";
            },
            static host => host.MapEvidenceEndpoints(Transport));
        var request = new EvidenceVaultIntakeRequestDto(
            "instrument", "60000000-0000-0000-0000-000000000001", channel, "synthetic-claimed-valuation.json",
            Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"marketValue\":\"995000.00\"}")), "application/json",
            SourceSystem: source, SourceReference: new string('a', 64))
        { Classification = EvidenceDocumentClassificationDto.ValuationSupport };

        using var response = await app.GetTestClient().PostAsJsonAsync("/api/workstation/evidence/vault/intake", request, Transport);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = (await response.Content.ReadFromJsonAsync<EvidenceEndpointErrorDto>(Transport))!;
        error.Code.Should().Be("reserved-evidence-origin");
        error.Message.Should().Contain("server calculation workflow");
        extractor.ReceivedCalls().Should().BeEmpty("a reserved-origin refusal precedes extraction");
        store.ReceivedCalls().Should().BeEmpty("an upload cannot create a server calculation receipt");
    }
}
