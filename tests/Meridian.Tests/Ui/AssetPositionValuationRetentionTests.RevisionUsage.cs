using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Valuation;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Tests.SecurityMaster;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Evidence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using static Meridian.Tests.SecurityMaster.AssetBondValuationFixture;

namespace Meridian.Tests.Ui;

public sealed partial class AssetPositionValuationRetentionTests
{
    private static Task<LedgerBookDto?> ResolveBookAsync(Guid id)
    {
        using var fixture = new AssetBondValuationFixture();
        return Task.FromResult(id == BookId ? fixture.Book : null);
    }

    private async Task<IReadOnlyList<BondValuationRevisionUse>> UsesAsync(long version = 7, string? tenant = null, string? company = null,
        Func<Guid, Task<LedgerBookDto?>>? authorize = null, int limit = 201)
        => await CreateStore().FindBondValuationsByRevisionAsync(SecurityId, version, tenant ?? Tenant, company ?? Company,
            authorize ?? ResolveBookAsync, limit);

    [Fact]
    public async Task RevisionIndex_AfterRestartUsesOnlyExactPinsAndCurrentAccess()
    {
        using var fixture = new AssetBondValuationFixture();
        var first = await fixture.ValueAsync();
        var retained = await CreateStore().RetainAssetPositionValuationAsync(first, Tenant, Company, Actor);
        fixture.Security = fixture.Security with { Version = 8 };
        var next = await fixture.ValueAsync();
        var revised = await CreateStore().RetainAssetPositionValuationAsync(next, Tenant, Company, Actor);

        var only = (await UsesAsync()).Should().ContainSingle().Subject;
        only.CalculationId.Should().Be(retained.CalculationId);
        only.PriceReceiptId.Should().Be(PriceReceiptId);
        only.PriceAsOf.Should().Be(first.ObservedAsOf!.Value);
        only.LedgerBookId.Should().Be(BookId);
        (await UsesAsync(8)).Should().ContainSingle().Which.CalculationId.Should().Be(revised.CalculationId);
        (await UsesAsync(6)).Should().BeEmpty();
        await Assert.ThrowsAsync<ArgumentException>(() => UsesAsync(company: "all"));
        await Assert.ThrowsAsync<ArgumentException>(() => UsesAsync(tenant: "ALL"));
        (await UsesAsync(company: "other")).Should().BeEmpty();
        (await UsesAsync(tenant: "other")).Should().BeEmpty();
        (await UsesAsync(authorize: _ => Task.FromResult<LedgerBookDto?>(null))).Should().BeEmpty();
        (await CreateStore().FindBondValuationsByRevisionAsync(Guid.NewGuid(), 7, Tenant, Company, ResolveBookAsync, 201)).Should().BeEmpty();
    }

    [Fact]
    public async Task MissingIndex_IsNotRebuiltOnReads_AndIdempotentRetentionRepairsIt()
    {
        using var fixture = new AssetBondValuationFixture();
        var value = await fixture.ValueAsync();
        var first = await CreateStore().RetainAssetPositionValuationAsync(value, Tenant, Company, Actor);
        var path = Directory.EnumerateFiles(_root, "*.ref", SearchOption.AllDirectories).Single();
        File.Delete(path);

        (await UsesAsync()).Should().BeEmpty();
        (await ListAsync(CreateStore())).Single().ContentHashSha256.Should().Be(first.ContentHashSha256);
        File.Exists(path).Should().BeFalse();

        var retry = await CreateStore().RetainAssetPositionValuationAsync(value, Tenant, Company, Actor);

        retry.ContentHashSha256.Should().Be(first.ContentHashSha256);
        retry.VaultId.Should().Be(first.VaultId);
        (await UsesAsync()).Should().ContainSingle().Which.CalculationId.Should().Be(first.CalculationId);
    }

    [Fact]
    public async Task LocatorCannotGrantAccessToAnotherCompany_OrRevealTruncationForDeniedBooks()
    {
        using var fixture = new AssetBondValuationFixture();
        var value = await fixture.ValueAsync();
        var own = await CreateStore().RetainAssetPositionValuationAsync(value, Tenant, Company, Actor);
        var path = Directory.EnumerateFiles(_root, "*.ref", SearchOption.AllDirectories).Single();
        var foreign = await CreateStore().RetainAssetPositionValuationAsync(value, Tenant, "other", Actor);
        await File.WriteAllTextAsync(path, foreign.VaultId);

        (await UsesAsync(authorize: _ => Task.FromResult<LedgerBookDto?>(null), limit: 1)).Should().BeEmpty();
        await Assert.ThrowsAsync<InvalidDataException>(() => UsesAsync());
        await File.WriteAllTextAsync(path, own.VaultId);
        (await UsesAsync(authorize: _ => Task.FromResult<LedgerBookDto?>(fixture.Book with { FundProfileId = "new-fund" }))).Should().BeEmpty();
        (await UsesAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task CalculationWithoutExactPriceOrTermsEvidence_IsNotInferredFromItsSubject()
    {
        using var fixture = new AssetBondValuationFixture();
        var value = await fixture.ValueAsync();
        foreach (var incomplete in new[]
        {
            value with { SelectionReceiptId = null },
            value with { SelectionReceiptId = Guid.NewGuid() },
            value with { Inputs = value.Inputs.Where(pin => pin.Kind != "SecurityTerms").ToArray() },
            value with { Inputs = value.Inputs.Where(pin => pin.Kind != "PriceSelectionReceipt").ToArray() },
            value with { BondExplanation = value.BondExplanation! with { SecurityVersion = 8 } },
            value with { BondExplanation = value.BondExplanation! with { PriceSelectionContentSha256 = new string('0', 64) } },
            value with { BondExplanation = value.BondExplanation! with { InputEvidence = null } }
        })
        {
            var original = incomplete with { CalculationId = AssetPositionValuationIdentity.Compute(incomplete) };
            await CreateStore().RetainAssetPositionValuationAsync(original, Tenant, Company, Actor);
        }
        (await UsesAsync()).Should().BeEmpty();
        (await UsesAsync(8)).Should().BeEmpty();
        (await ListAsync(CreateStore())).Should().HaveCount(7);
    }

    [Fact]
    public async Task UsageEndpoint_SharedInstrumentReturnsOnlyTheCallersVerifiedValuationAndPrice()
    {
        using var fixture = new AssetBondValuationFixture();
        var original = await fixture.ValueAsync();
        var mine = await CreateStore().RetainAssetPositionValuationAsync(original, Tenant, Company, Actor);
        var otherReceipt = Guid.NewGuid();
        fixture.Selection = fixture.Selection! with { SelectionReceiptId = otherReceipt, GoldenCopyPrice = 99m };
        fixture.Request = fixture.Request with { SelectionReceiptId = otherReceipt };
        var other = await CreateStore().RetainAssetPositionValuationAsync(await fixture.ValueAsync(), Tenant, "other", Actor);

        var result = await ReadUsageAsync(fixture);

        var calculation = result.Items.Should().ContainSingle(item => item.Kind == "position-valuation").Subject;
        calculation.Id.Should().Be(mine.CalculationId);
        calculation.PriceReceiptId.Should().Be(PriceReceiptId);
        calculation.LedgerBookId.Should().Be(BookId);
        result.Items.Should().ContainSingle(item => item.Kind == "price-receipt").Which.Id.Should().Be(PriceReceiptId.ToString("D"));
        result.Untraced.Should().Contain(gap => gap.Kind == "price-receipt" && gap.Reason.Contains("Standalone"));
        result.Untraced.Should().Contain(gap => gap.Kind == "cash-flow-receipt");
        result.Truncated.Should().BeFalse();
        JsonSerializer.Serialize(result).Should().NotContain(other.CalculationId).And.NotContain(otherReceipt.ToString("D"))
            .And.NotContain(AccountId).And.NotContain(PositionId.ToString("D")).And.NotContain(Actor);
        (await ReadUsageAsync(fixture, version: 6)).Items.Should().BeEmpty();
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("company")]
    [InlineData("book-owner")]
    [InlineData("scoped-denial")]
    [InlineData("ledger-only-denial")]
    [InlineData("reassigned-node")]
    [InlineData("reassigned-kind")]
    [InlineData("unknown-kind")]
    [InlineData("role")]
    [InlineData("anonymous")]
    [InlineData("api-key")]
    public async Task UsageEndpoint_UnauthorizedValuationIsIndistinguishableFromAnEmptyIndex(string denied)
    {
        using var fixture = new AssetBondValuationFixture();
        var before = await ReadUsageAsync(fixture, denied);
        await CreateStore().RetainAssetPositionValuationAsync(await fixture.ValueAsync(), Tenant, Company, Actor);
        var after = await ReadUsageAsync(fixture, denied);

        after.Should().BeEquivalentTo(before);
        after.Items.Should().BeEmpty();
        after.Untraced.Should().Contain(gap => gap.Kind == "position-valuation");
    }

    [Fact]
    public async Task UsageEndpoint_MissingServerReceiptFailsClosedAndReportsUnreadableEvidence()
    {
        using var fixture = new AssetBondValuationFixture();
        await CreateStore().RetainAssetPositionValuationAsync(await fixture.ValueAsync(), Tenant, Company, Actor);
        var marker = Directory.EnumerateFiles(_root, "*.json", SearchOption.AllDirectories)
            .Single(path => Path.GetFileName(Path.GetDirectoryName(path)) == "_idempotent-intake");
        File.Delete(marker);

        var usage = await ReadUsageAsync(fixture);

        usage.Items.Should().BeEmpty();
        usage.Untraced.Should().Contain(gap => gap.Kind == "position-valuation" && gap.Reason.Contains("could not be read"));
    }

    private async Task<SecurityRevisionUsageDto> ReadUsageAsync(AssetBondValuationFixture fixture, string? denied = null, int version = 7)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        var books = Substitute.For<ILedgerBookService>();
        var currentBook = denied switch
        {
            "reassigned-node" => fixture.Book with { FundStructureNodeId = Guid.NewGuid() },
            "unknown-kind" => fixture.Book with { FundStructureNodeKind = (FundStructureNodeKindDto)9 },
            "reassigned-kind" => fixture.Book with { FundStructureNodeKind = FundStructureNodeKindDto.Fund },
            _ => fixture.Book
        };
        books.GetBookAsync(BookId, Arg.Any<CancellationToken>()).Returns(currentBook);
        var ownership = Substitute.For<IFundProfileTenancyRegistry>();
        ownership.ResolveAsync(FundId, Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership(FundId,
            Tenant, denied == "book-owner" ? "foreign" : Company));
        var authorization = Substitute.For<IScopedAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<string>(), Arg.Any<UserPermission>(), Arg.Any<AccessScopeKindDto>(),
            Arg.Any<Guid?>(), Arg.Any<UserPermission>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                var permission = call.ArgAt<UserPermission>(1);
                var allowed = denied != "scoped-denial" && (denied != "ledger-only-denial" || permission != UserPermission.ViewLedgerReports);
                return new ScopedAuthorizationDecisionDto(allowed, Actor, permission, call.ArgAt<AccessScopeKindDto>(2),
                    currentBook.FundStructureNodeId, allowed ? "Allowed" : "Denied");
            });
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterWorkbenchCommandService>());
        builder.Services.AddSingleton(fixture.Securities).AddSingleton(books).AddSingleton(ownership).AddSingleton(authorization)
            .AddSingleton<IEvidenceArtifactStore>(CreateStore());
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = denied == "role" ? UserPermission.ViewSecurityMaster :
                UserPermission.ViewSecurityMaster | UserPermission.ViewLedgerReports;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = denied == "tenant" ? "foreign" : Tenant;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = denied == "company" ? "foreign" : Company;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = Actor;
            if (denied == "anonymous")
                context.Items[LoginSessionMiddleware.AnonymousPrincipalKey] = true;
            if (denied == "api-key")
                context.Items[ApiKeyMiddleware.ApiKeyPrincipalKey] = true;
            await next();
        });
        app.MapSecurityMasterWorkbenchEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        using var response = await app.GetTestClient().GetAsync($"/api/security-master/{SecurityId}/revisions/{version}/usage");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        return (await response.Content.ReadFromJsonAsync<SecurityRevisionUsageDto>())!;
    }
}
