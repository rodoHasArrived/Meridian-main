using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class BrokerageAccountLinkHistoryTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 3, 2, 14, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-link-history-tests", Guid.NewGuid().ToString("N"));
    private readonly MutableTime _time = new(Start);
    private readonly ServiceProvider _services;
    private readonly BrokeragePortfolioSyncService _sync;

    public BrokerageAccountLinkHistoryTests()
    {
        Directory.CreateDirectory(_root);
        var services = new ServiceCollection();
        services.AddSingleton<IFundAccountService, InMemoryFundAccountService>();
        services.AddSingleton<TimeProvider>(_time);
        _services = services.BuildServiceProvider();
        _sync = new BrokeragePortfolioSyncService(new BrokeragePortfolioSyncOptions(_root, TimeSpan.FromMinutes(30), "alpaca"),
            catalogs: [], portfolioAdapters: [], activityAdapters: [], services: _services,
            logger: NullLogger<BrokeragePortfolioSyncService>.Instance);
    }

    [Fact]
    public async Task Relink_AppendsAnEffectiveDatedRecordAndMovesTheCurrentPointer()
    {
        var fundAccountId = await CreateAccountAsync();
        await _sync.LinkAccountAsync(fundAccountId, new("alpaca", "PA-FIRST", "First", "operator-a", ConnectionId: " conn-1 "));
        _time.Now = Start.AddDays(3);
        await _sync.LinkAccountAsync(fundAccountId, new("alpaca", "PA-SECOND", "Second", "operator-b", ConnectionId: "conn-2"));

        var history = (await _sync.GetLinkHistoryAsync(fundAccountId))!;
        history.Links.Should().HaveCount(2);
        var (first, second) = (history.Links[0], history.Links[1]);
        first.Record.Should().BeEquivalentTo(new
        {
            ProviderId = "alpaca",
            ExternalAccountId = "PA-FIRST",
            ConnectionId = "conn-1",
            EffectiveFrom = Start,
            LinkedBy = "operator-a",
            SupersedesLinkId = (Guid?)null,
            SchemaVersion = BrokerageAccountLinkRecordDto.CurrentSchemaVersion
        });
        first.EffectiveTo.Should().Be(Start.AddDays(3));
        first.IsCurrent.Should().BeFalse();
        second.Record.ExternalAccountId.Should().Be("PA-SECOND");
        second.Record.SupersedesLinkId.Should().Be(first.Record.LinkId);
        second.EffectiveTo.Should().BeNull();
        second.IsCurrent.Should().BeTrue();

        (await _sync.GetStatusAsync(fundAccountId)).ExternalAccountId.Should().Be("PA-SECOND",
            "the current-link pointer that sync and carry-forward read still names the latest link");
        Directory.GetFiles(HistoryDirectory(fundAccountId)).Should().HaveCount(2).And.OnlyContain(path => path.EndsWith(".json"));
    }

    [Fact]
    public async Task RelinkAtTheSameInstant_KeepsSupersessionOrder()
    {
        var fundAccountId = await CreateAccountAsync();
        foreach (var account in new[] { "PA-1", "PA-2", "PA-3" })
            await _sync.LinkAccountAsync(fundAccountId, new("alpaca", account));

        var links = (await _sync.GetLinkHistoryAsync(fundAccountId))!.Links;
        links.Select(link => link.Record.ExternalAccountId).Should().Equal("PA-1", "PA-2", "PA-3");
        links[^1].IsCurrent.Should().BeTrue();
    }

    [Fact]
    public async Task LegacyPointer_IsSeededIntoHistoryExactlyOnce()
    {
        var fundAccountId = await CreateAccountAsync();
        var legacy = new WorkstationBrokerageAccountLinkDto(fundAccountId, "alpaca", "PA-LEGACY", "Legacy", Start.AddDays(-30), "migrated");
        Directory.CreateDirectory(Path.Combine(_root, "links"));
        await File.WriteAllTextAsync(Path.Combine(_root, "links", $"{fundAccountId:N}.json"),
            JsonSerializer.Serialize(legacy, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        var firstRead = (await _sync.GetLinkHistoryAsync(fundAccountId))!;
        var secondRead = (await _sync.GetLinkHistoryAsync(fundAccountId))!;
        var seeded = firstRead.Links.Should().ContainSingle().Subject;
        secondRead.Links.Should().ContainSingle().Which.Record.LinkId.Should().Be(seeded.Record.LinkId);
        seeded.Record.ExternalAccountId.Should().Be("PA-LEGACY");
        seeded.Record.EffectiveFrom.Should().Be(Start.AddDays(-30));
        seeded.IsCurrent.Should().BeTrue();
        Directory.GetFiles(HistoryDirectory(fundAccountId)).Should().ContainSingle();

        await _sync.LinkAccountAsync(fundAccountId, new("alpaca", "PA-NEW"));
        var links = (await _sync.GetLinkHistoryAsync(fundAccountId))!.Links;
        links.Select(link => link.Record.ExternalAccountId).Should().Equal("PA-LEGACY", "PA-NEW");
        links[1].Record.SupersedesLinkId.Should().Be(seeded.Record.LinkId);
        links[0].EffectiveTo.Should().Be(Start);
    }

    [Fact]
    public async Task History_IsEmptyBeforeAnyLinkAndAbsentForAnUnknownAccount()
    {
        var fundAccountId = await CreateAccountAsync();
        (await _sync.GetLinkHistoryAsync(fundAccountId))!.Links.Should().BeEmpty();
        (await _sync.GetLinkHistoryAsync(Guid.NewGuid())).Should().BeNull();
    }

    private async Task<Guid> CreateAccountAsync()
    {
        var id = Guid.NewGuid();
        await _services.GetRequiredService<IFundAccountService>().CreateAccountAsync(new CreateAccountRequest(
            id, AccountTypeDto.Brokerage, $"LINK-{id:N}"[..12], "Link history account", "USD", Start.AddDays(-60), "tests"));
        return id;
    }

    private string HistoryDirectory(Guid fundAccountId) => Path.Combine(_root, "links", $"{fundAccountId:N}", "history");

    public void Dispose()
    {
        _services.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed class MutableTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
