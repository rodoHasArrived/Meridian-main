using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Meridian.Storage.SecurityMaster;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using ContractsSecurityMasterQueryService = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;

namespace Meridian.Tests.Ui;

/// <summary>
/// Drives the close-price source workflow the browser workstation uses through the real HTTP routes
/// and the real pricing service: define a hierarchy, record source observations, preview the
/// selection, replay its receipt, and compare the latest source prices. Only storage is in memory.
/// </summary>
public sealed class SecurityMasterPricingSelectionEndpointsTests
{
    private static readonly Guid SecurityId = Guid.Parse("4b0c3c56-9d7e-4c43-8a4f-1d2a3b4c5d6e");
    private const string AccountId = "account-alpha";
    private static readonly DateTimeOffset HierarchyAsOf = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Cutoff = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task OperatorCanRecordSourcePrices_PreviewTheSelection_AndReplayItsReceipt()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewSecurityMaster | UserPermission.ModifySecurityMaster);
        var client = app.GetTestClient();

        // Before any observation exists, the route explains what a selection needs.
        using (var empty = await client.GetAsync(GoldenCopy($"accountId={AccountId}&asOf={Iso(Cutoff)}")))
        {
            empty.StatusCode.Should().Be(HttpStatusCode.NotFound);
            using var body = JsonDocument.Parse(await empty.Content.ReadAsStringAsync());
            body.RootElement.GetProperty("code").GetString().Should().Be("no-eligible-price-selection");
            body.RootElement.GetProperty("error").GetString().Should().Contain("pricing hierarchy");
        }

        (await client.PutAsJsonAsync(Route(UiApiRoutes.SecurityMasterPricingHierarchy), new SecurityPricingHierarchyDto(
            SecurityId, AccountId,
            [new PricingHierarchyEntryDto(1, "dealer", "Dealer quote", 2), new PricingHierarchyEntryDto(2, "evaluated", "Evaluated", 5)],
            HierarchyAsOf, UpdatedBy: string.Empty), Json)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await RecordAsync(client, "dealer", 101.25m, Cutoff.AddDays(-1))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await RecordAsync(client, "evaluated", 100m, Cutoff.AddDays(-2))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await RecordAsync(client, "outside-hierarchy", 99m, Cutoff.AddDays(-1))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var preview = await client.GetAsync(GoldenCopy($"accountId={AccountId}&asOf={Iso(Cutoff)}&knownAt={Iso(DateTimeOffset.UtcNow)}"));
        preview.StatusCode.Should().Be(HttpStatusCode.OK);
        var selection = (await preview.Content.ReadFromJsonAsync<SecurityPriceGoldenCopyDto>(Json))!;
        selection.SelectedSource.Should().Be("dealer");
        selection.GoldenCopyPrice.Should().Be(101.25m);
        selection.Unit.Should().Be(SecurityPriceUnit.CurrencyPerUnit);
        selection.IsStaleFallback.Should().BeFalse();
        selection.DaysStale.Should().Be(1);
        selection.HierarchyAsOf.Should().Be(HierarchyAsOf);
        selection.HierarchySnapshot!.Entries.Select(entry => entry.SourceId).Should().Equal("dealer", "evaluated");
        selection.ComparisonPrices.Should().ContainSingle(row => row.SourceId == "evaluated" && row.PctDiffFromGoldenCopy == -1.2346m);
        selection.SelectionReceiptId.Should().NotBeNull();

        using var replay = await client.GetAsync(GoldenCopy($"accountId={AccountId}&receiptId={selection.SelectionReceiptId}"));
        replay.StatusCode.Should().Be(HttpStatusCode.OK);
        var replayed = (await replay.Content.ReadFromJsonAsync<SecurityPriceGoldenCopyDto>(Json))!;
        replayed.SelectionReceiptId.Should().Be(selection.SelectionReceiptId);
        replayed.GoldenCopyPrice.Should().Be(selection.GoldenCopyPrice);
        replayed.EvaluatedAsOf.Should().Be(Cutoff);

        // Latest source observations include sources the hierarchy does not consult.
        var latest = await client.GetFromJsonAsync<SecurityComparisonPriceDto[]>(Route(UiApiRoutes.SecurityMasterPriceComparison), Json);
        latest!.Select(row => row.SourceId).Should().Equal("dealer", "evaluated", "outside-hierarchy");
    }

    [Fact]
    public async Task SourcePriceRecording_RefusesUnspecifiedUnits_ReplacedObservations_AndReadOnlyOperators()
    {
        await using var writer = await CreateAppAsync(UserPermission.ViewSecurityMaster | UserPermission.ModifySecurityMaster);
        var client = writer.GetTestClient();

        using (var unspecified = await RecordAsync(client, "dealer", 100m, Cutoff, SecurityPriceUnit.Unspecified))
        {
            unspecified.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await unspecified.Content.ReadAsStringAsync()).Should().Contain("explicit quote unit");
        }

        (await RecordAsync(client, "dealer", 100m, Cutoff)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        using (var replaced = await RecordAsync(client, "dealer", 100.5m, Cutoff))
            replaced.StatusCode.Should().Be(HttpStatusCode.Conflict);

        using (var mismatched = await client.PostAsJsonAsync(Route(UiApiRoutes.SecurityMasterRecordRawPrice),
            new RecordRawPriceRequest(Guid.NewGuid(), "dealer", 1m, Cutoff, string.Empty, SecurityPriceUnit.CurrencyPerUnit), Json))
            mismatched.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        await using var reader = await CreateAppAsync(UserPermission.ViewSecurityMaster);
        using var refused = await RecordAsync(reader.GetTestClient(), "dealer", 100m, Cutoff.AddDays(1));
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task UnknownSelectionReceipt_IsExplainedSeparatelyFromMissingEligibility()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewSecurityMaster);
        using var response = await app.GetTestClient().GetAsync(GoldenCopy($"accountId={AccountId}&receiptId={Guid.NewGuid()}"));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("code").GetString().Should().Be("price-selection-receipt-not-found");
    }

    // Mirrors the browser body: the exact decimal travels as text and the server supplies the actor.
    private static Task<HttpResponseMessage> RecordAsync(HttpClient client, string source, decimal price, DateTimeOffset asOf,
        SecurityPriceUnit unit = SecurityPriceUnit.CurrencyPerUnit)
        => client.PostAsJsonAsync(Route(UiApiRoutes.SecurityMasterRecordRawPrice), new
        {
            securityId = SecurityId,
            sourceId = source,
            price = price.ToString(System.Globalization.CultureInfo.InvariantCulture),
            priceAsOf = asOf,
            unit = unit.ToString()
        }, Json);

    private static string Route(string template) => template.Replace("{securityId:guid}", SecurityId.ToString());
    private static string GoldenCopy(string query) => $"{Route(UiApiRoutes.SecurityMasterPriceGoldenCopy)}?{query}";
    private static string Iso(DateTimeOffset value) => Uri.EscapeDataString(value.ToString("O"));

    private async Task<WebApplication> CreateAppAsync(UserPermission permissions)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        var query = Substitute.For<ContractsSecurityMasterQueryService>();
        query.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(new SecurityDetailDto(
            SecurityId, "Equity", SecurityStatusDto.Active, "Synthetic Pricing Equity", "USD",
            JsonSerializer.SerializeToElement(new { currency = "USD" }), JsonSerializer.SerializeToElement(new { }),
            Array.Empty<SecurityIdentifierDto>(), Array.Empty<SecurityAliasDto>(), Version: 1, HierarchyAsOf.AddDays(-30), null));
        builder.Services.AddSingleton(query);
        builder.Services.AddSingleton(Substitute.For<ISecurityValidationService>());
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterService>());
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterConflictService>());
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterIngestStatusService>());
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterImportService>());
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterEventStore>());
        builder.Services.AddSingleton<ISecurityMasterPricingStore>(Store);
        builder.Services.AddSingleton<ISecurityMasterPricingService>(sp => new SecurityMasterPricingService(
            sp.GetRequiredService<ISecurityMasterPricingStore>(), query, NullLogger<SecurityMasterPricingService>.Instance));

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "pricing.operator@example.test";
            await next();
        });
        app.MapSecurityMasterEndpoints(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        await app.StartAsync();
        return app;
    }

    // Each test creates its own store through this property so retained state never leaks between tests.
    private InMemoryPricingStore Store { get; } = new();

    /// <summary>Retains hierarchy versions, observations and receipts with the same write rules as PostgreSQL.</summary>
    private sealed class InMemoryPricingStore : ISecurityMasterPricingStore
    {
        public Task<IReadOnlyList<SecurityPricingSourceUse>> ListHierarchySourcesAsync(string sourceIdSuffix, DateTimeOffset asOf, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SecurityPricingSourceUse>>([]);

        private readonly List<SecurityPricingHierarchyDto> _hierarchies = [];
        private readonly List<(SecurityRawPriceDto Price, Guid SecurityId, string RecordedBy, DateTimeOffset RecordedAt)> _prices = [];
        private readonly ConcurrentDictionary<(Guid, string, Guid), SecurityPriceGoldenCopyDto> _selections = new();
        private readonly object _gate = new();

        public Task<SecurityPricingHierarchyDto?> GetHierarchyAsync(Guid securityId, string? accountId, CancellationToken ct = default)
        {
            lock (_gate)
                return Task.FromResult(_hierarchies.Where(h => h.SecurityId == securityId && Account(h.AccountId) == Account(accountId))
                    .OrderByDescending(h => h.AsOf).FirstOrDefault());
        }

        public Task<SecurityPricingHierarchyDto?> GetHierarchyAsOfAsync(Guid securityId, string? accountId, DateTimeOffset asOf,
            CancellationToken ct = default, DateTimeOffset? knownAt = null)
        {
            lock (_gate)
                return Task.FromResult(_hierarchies.Where(h => h.SecurityId == securityId && Account(h.AccountId) == Account(accountId) && h.AsOf <= asOf)
                    .OrderByDescending(h => h.AsOf).FirstOrDefault());
        }

        public Task UpsertHierarchyAsync(SecurityPricingHierarchyDto hierarchy, CancellationToken ct = default)
        {
            lock (_gate)
                _hierarchies.Add(hierarchy);
            return Task.CompletedTask;
        }

        public Task RecordRawPriceAsync(RecordRawPriceRequest request, CancellationToken ct = default)
        {
            if (request.Unit == SecurityPriceUnit.Unspecified)
                throw new ArgumentException("An explicit price quote unit is required.", nameof(request));
            var source = request.SourceId.Trim().ToLowerInvariant();
            lock (_gate)
            {
                var retained = _prices.FirstOrDefault(p => p.SecurityId == request.SecurityId && p.Price.SourceId == source && p.Price.PriceAsOf == request.PriceAsOf);
                if (retained.Price is not null)
                {
                    if (retained.Price.Price != request.Price || retained.Price.Unit != request.Unit || retained.RecordedBy != request.RecordedBy)
                        throw new InvalidOperationException("A retained price observation cannot be replaced; record a new observation timestamp.");
                    return Task.CompletedTask;
                }
                _prices.Add((new SecurityRawPriceDto(source, request.Price, request.PriceAsOf, request.Unit) { Quotation = request.Quotation },
                    request.SecurityId, request.RecordedBy, DateTimeOffset.UtcNow));
            }
            return Task.CompletedTask;
        }

        public Task RetainPriceSelectionAsync(SecurityPriceGoldenCopyDto selection, string? accountId, CancellationToken ct = default)
        {
            _selections[(selection.SecurityId, Account(accountId), selection.SelectionReceiptId!.Value)] = selection;
            return Task.CompletedTask;
        }

        public Task<SecurityPriceGoldenCopyDto?> GetPriceSelectionAsync(Guid securityId, string? accountId, Guid receiptId, CancellationToken ct = default)
            => Task.FromResult(_selections.TryGetValue((securityId, Account(accountId), receiptId), out var selection) ? selection : null);

        public Task<IReadOnlyList<SecurityRawPriceDto>> GetRawPricesAsync(Guid securityId, DateTimeOffset asOf,
            CancellationToken ct = default, DateTimeOffset? knownAt = null)
        {
            var known = knownAt ?? DateTimeOffset.UtcNow;
            lock (_gate)
                return Task.FromResult<IReadOnlyList<SecurityRawPriceDto>>(_prices
                    .Where(p => p.SecurityId == securityId && p.Price.PriceAsOf <= asOf && p.RecordedAt <= known)
                    .GroupBy(p => p.Price.SourceId)
                    .Select(g => g.OrderByDescending(p => p.Price.PriceAsOf).First().Price)
                    .ToArray());
        }

        public Task RetainClosePriceSnapshotAsync(SecurityClosePriceSnapshotDto snapshot, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RetainClosePriceApprovalAsync(string accountId, string bookId, DateOnly valuationDate, SecurityClosePriceApprovalDto approval, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SecurityClosePriceSetDto?> GetClosePriceSetAsync(string accountId, string bookId, DateOnly valuationDate, Guid snapshotId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<SecurityClosePriceSetDto>> GetClosePriceSetsAsync(string accountId, string bookId, DateOnly valuationDate, CancellationToken ct = default) => throw new NotSupportedException();

        private static string Account(string? accountId) => string.IsNullOrWhiteSpace(accountId) ? string.Empty : accountId.Trim();
    }
}
