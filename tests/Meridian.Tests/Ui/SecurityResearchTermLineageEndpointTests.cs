using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Tests.SecurityMaster;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed class SecurityResearchTermLineageEndpointTests : IDisposable
{
    private static readonly SecurityMasterImpactScope Scope = new("tenant", "company");
    private static readonly string ReceiptId = new('a', 64);
    private const UserPermission ReadBoth = UserPermission.ViewStrategies | UserPermission.ViewSecurityMaster;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-term-lineage-{Guid.NewGuid():N}");
    private readonly ISecurityMasterImpactPreviewService _previews = Substitute.For<ISecurityMasterImpactPreviewService>();
    private readonly StrategyBuilderEvidenceStore _research;

    public SecurityResearchTermLineageEndpointTests() => _research = new(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    [Theory]
    [InlineData(UserPermission.ViewStrategies)]
    [InlineData(UserPermission.ViewSecurityMaster)]
    public async Task BothReadPermissionsAreRequiredBeforeReceiptLookup(UserPermission permission)
    {
        await using var app = await HostAsync(permission);
        using var response = await app.GetTestClient().GetAsync($"/api/security-master/impact-previews/{ReceiptId}/research-lineage");
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await _previews.DidNotReceiveWithAnyArgs().GetAsync(default!, default!, default);
    }

    [Fact]
    public async Task MissingReceiptIsNotDisclosed()
    {
        await using var app = await HostAsync(ReadBoth);
        using var response = await app.GetTestClient().GetAsync($"/api/security-master/impact-previews/{ReceiptId}/research-lineage");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ExactInputIsRequiredAndUnscopedOrForeignEvidenceIsNeverIncluded()
    {
        var receipt = Receipt();
        _previews.GetAsync(Scope, ReceiptId, Arg.Any<CancellationToken>()).Returns(receipt);
        var fact = new StrategyBuilderSecurityTermInput(receipt.SecurityId, 1, "A", "SYN",
            "preferredTerms.dividendRate", "dividend_rate", "0.0500", 0.05);
        var good = Record([fact]);
        await _research.AppendEvidenceAsync("tenant", "company", good);
        await _research.AppendEvidenceAsync("tenant", "company", Record(null));
        await _research.AppendEvidenceAsync("tenant", "company", Record([]));
        await _research.AppendEvidenceAsync("tenant", "company", Record(
        [
            fact with { SecurityId = Guid.NewGuid() }, fact with { StreamVersion = 2 },
            fact with { TermPath = "other" }, fact with { SourceValue = "0.06" }, fact with { EngineValue = 0.06 },
            fact with { ReferenceField = "other" }
        ]));
        await _research.AppendEvidenceAsync("foreign", "company", Record([fact]));
        await _research.AppendEvidenceAsync("tenant", "foreign", Record([fact]));

        await using var app = await HostAsync(ReadBoth);
        using var response = await app.GetTestClient().GetAsync($"/api/security-master/impact-previews/{ReceiptId}/research-lineage");
        response.EnsureSuccessStatusCode();
        var lineage = (await response.Content.ReadFromJsonAsync<StrategyResearchTermLineage>())!;
        lineage.ScannedRecords.Should().Be(4);
        lineage.UnknownRecords.Should().Be(1);
        lineage.Truncated.Should().BeFalse();
        lineage.Matches.Should().ContainSingle().Which.EvidenceId.Should().Be(good.EvidenceId);
        lineage.ChangedTerms.Should().ContainSingle().Which.ProposedValue.Should().Be("0.06");
        await _previews.DidNotReceiveWithAnyArgs().CreateAsync(default, default, default!, default);
    }

    [Fact]
    public async Task NoComparableChangeDoesNotReportExposureAndUnreadableHistoryIsBounded()
    {
        var receipt = Receipt();
        var noChange = await _research.FindTermLineageAsync(receipt with { ProposedTerms = receipt.PreviousTerms });
        noChange.ChangedTerms.Should().BeEmpty();
        noChange.Matches.Should().BeEmpty();

        await _research.AppendEvidenceAsync("tenant", "company", Record(null));
        var folder = Path.GetDirectoryName(Directory.EnumerateFiles(_root, "*.json", SearchOption.AllDirectories).Single())!;
        for (var i = 0; i < 100; i++)
            await File.WriteAllTextAsync(Path.Combine(folder, $"evidence-malformed-{i}.json"), "{");
        var bounded = await _research.FindTermLineageAsync(receipt);
        bounded.ScannedRecords.Should().Be(100);
        bounded.UnknownRecords.Should().Be(100);
        bounded.Truncated.Should().BeTrue();
        bounded.Matches.Should().BeEmpty();
        var last = await _research.FindTermLineageAsync(receipt, cursor: bounded.NextCursor);
        last.ScannedRecords.Should().Be(1);
        last.UnknownRecords.Should().Be(1);
        last.NextCursor.Should().BeNull();

        _previews.GetAsync(Scope, ReceiptId, Arg.Any<CancellationToken>()).Returns(receipt);
        await using var app = await HostAsync(ReadBoth);
        using var response = await app.GetTestClient().GetAsync($"/api/security-master/impact-previews/{ReceiptId}/research-lineage?cursor=invalid");
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var foreignCursor = () => _research.FindTermLineageAsync(receipt with { ContentSha256 = new string('b', 64) }, cursor: bounded.NextCursor);
        await foreignCursor.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task ReplacingAContainerMatchesOnlyItsChangedChildrenAndRetainsExplicitClears()
    {
        var receipt = Receipt();
        var previous = receipt.PreviousTerms with
        {
            AssetSpecificTerms = JsonSerializer.SerializeToElement(new
            {
                preferredTerms = new { redemptionPrice = 105m, dividendRate = 0.05m },
                convertibleTerms = new { conversionRatio = 1.5m, conversionPrice = 24m }
            })
        };
        receipt = receipt with
        {
            PreviousTerms = previous,
            ProposedTerms = previous with
            {
                AssetSpecificTerms = JsonSerializer.SerializeToElement(new
                {
                    preferredTerms = new { dividendRate = 0.05m },
                    convertibleTerms = new { conversionRatio = 2m, conversionPrice = 30m }
                })
            }
        };
        var fields = new[]
        {
            ("preferredTerms.redemptionPrice", "redemption_price", "105", 105d),
            ("preferredTerms.dividendRate", "dividend_rate", "0.05", 0.05d),
            ("convertibleTerms.conversionRatio", "conversion_ratio", "1.5", 1.5d),
            ("convertibleTerms.conversionPrice", "conversion_price", "24", 24d)
        };
        var facts = fields.Select(f => new StrategyBuilderSecurityTermInput(receipt.SecurityId, 1, "X", "SYN",
            f.Item1, f.Item2, f.Item3, f.Item4)).ToArray();
        await _research.AppendEvidenceAsync("tenant", "company", Record(facts));
        var result = await _research.FindTermLineageAsync(receipt);
        result.Matches.Should().ContainSingle().Which.Inputs.Select(i => i.ReferenceField)
            .Should().BeEquivalentTo(new[] { "redemption_price", "conversion_ratio", "conversion_price" });
        result.ChangedTerms.Single(c => c.ReferenceField == "redemption_price").ProposedValue.Should().BeNull();
        result.ChangedTerms.Single(c => c.ReferenceField == "conversion_ratio").ProposedValue.Should().Be("2");
    }

    private static SecurityMasterImpactPreviewReceipt Receipt()
    {
        var receipt = SecurityCashFlowReceiptDiffTests.Receipt(null, null);
        var previous = receipt.PreviousTerms with
        {
            AssetSpecificTerms = JsonSerializer.SerializeToElement(new { preferredTerms = new { dividendRate = 0.05m } }),
            Version = 1
        };
        return receipt with
        {
            Scope = Scope,
            PreviousTerms = previous,
            ProposedTerms = previous with { AssetSpecificTerms = JsonSerializer.SerializeToElement(new { preferredTerms = new { dividendRate = 0.06m } }) }
        };
    }

    private static StrategyBuilderEvidenceRecord Record(IReadOnlyList<StrategyBuilderSecurityTermInput>? inputs)
    {
        var definition = StrategyDefinitionExamples.MeanReversionDip("SYN");
        var summary = new StrategyBuilderBacktestSummary(100m, 100m, 0m, 0m, 0m, 0d, 0m, 0, 0d, 0m, 0m, 0, 1);
        return new(StrategyBuilderEvidenceStore.NewId(DateTimeOffset.UnixEpoch), "example",
            StrategyDefinitionStore.ComputeRevision(definition), StrategyDefinitionStore.ComputeEconomicFingerprint(definition),
            StrategyBuilderEvidenceKind.Backtest, DateTimeOffset.UnixEpoch, "researcher",
            new(null, new(2026, 1, 5), new(2026, 1, 6)), [], definition,
            Backtest: new(summary, null, null, null, [], "fixture") { SecurityTermInputs = inputs });
    }

    private async Task<WebApplication> HostAsync(UserPermission permissions)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterWorkbenchCommandService>());
        builder.Services.AddSingleton(_research);
        builder.Services.AddSingleton(_previews);
        var accessor = Substitute.For<ISecurityMasterImpactScopeAccessor>();
        accessor.GetRequired().Returns(Scope);
        builder.Services.AddSingleton(accessor);
        var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            ctx.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            ctx.Items[LoginSessionMiddleware.CurrentTenantIdKey] = Scope.TenantId;
            ctx.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = Scope.CompanyId;
            ctx.Items[LoginSessionMiddleware.CurrentUserKey] = "researcher";
            await next();
        });
        app.MapSecurityMasterWorkbenchEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        return app;
    }
}
