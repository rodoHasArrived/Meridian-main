using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Backtesting;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.SecurityMaster;

/// <summary>Whose terms and corporate actions a replay uses when a ticker's record names more than one security.</summary>
public sealed partial class SecurityTermsAppliedThenPostgresTests
{
    [SecurityMasterDatabaseFact]
    public async Task ImportedBond_IsNeverReplayedAsTheSharesOfARetiredHolder()
    {
        var symbol = "OR" + _tag;
        var retired = await CreateAsync("Equity", symbol, new { shareClass = "Common" });
        await _writer.DeactivateAsync(new(retired, 1, new DateTimeOffset(2015, 1, 1, 0, 0, 0, TimeSpan.Zero), "test", "steward", null, "delisted"));
        var bond = await CreateWithSecondaryTickerAsync("Bond", symbol, DateTimeOffset.UtcNow);

        (await _query.FindTickerOwnersAsync(symbol, AppliedOn.StartOf(BeforeLoad).Instant, AppliedOn.StartOf(BeforeLoad).Instant)).Should().BeEmpty();
        await FluentActions.Awaiting(() => RunAsync(symbol, BeforeLoad, 98m)).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*2 securities*{bond}*Bond*not assumed to be shares*");
        Input(await RunAsync(symbol, AfterLoad, 98m)).SecurityId.Should().Be(bond);
    }

    [SecurityMasterDatabaseFact]
    public async Task DividendStoredOnAMergedDuplicate_IsStillPaid()
    {
        var symbol = "OM" + _tag;
        var duplicate = await CreateAsync("Equity", symbol, new { shareClass = "Common" });
        await StoreAsync(duplicate, CorporateActionEventTypes.Dividend, dividend: 5m);
        var before = (await RunAsync(symbol, BeforeLoad, 100m, quantity: 1_000)).Snapshots[^1].Cash;
        var survivor = await CreateWithSecondaryTickerAsync("Equity", symbol, Listed);
        await new SecurityMasterMergeService(_writer, _store, new PostgresSecurityMasterRedirectStore(_fixtureOptions), NullLogger<SecurityMasterMergeService>.Instance)
            .MergeAsync(new(duplicate, survivor, 1, "ops", "loaded twice"));

        var after = await RunAsync(symbol, BeforeLoad, 100m, quantity: 1_000);

        before.Should().Be(1_905_000m);
        after.Snapshots[^1].Cash.Should().Be(before, "a merge changes no history");
        Input(after).SecurityId.Should().Be(survivor);
        (await _query.FindMergedSecurityIdsAsync(survivor)).Should().Equal(duplicate);
        (await _query.FindMergedSecurityIdsAsync(duplicate)).Should().Equal(survivor);
        (await _query.FindMergedSecurityIdsAsync(Guid.NewGuid())).Should().BeEmpty();
    }

    [SecurityMasterDatabaseFact]
    public async Task RunStartingBeforeTheOwnersTicker_DoesNotApplyALaterHoldersSplit()
    {
        // After load both records are known but only one has the ticker during
        // the run. Rehearse retirement too, using a past date so that it is real.
        await CheckHolderAsync(AfterLoad, retired: false);
        await CheckHolderAsync(BeforeLoad, retired: true);
    }

    private async Task CheckHolderAsync(DateOnly runDate, bool retired)
    {
        var symbol = (retired ? "OG" : "OH") + _tag;
        var start = new DateTimeOffset(runDate, TimeOnly.MinValue, TimeSpan.Zero);
        var owner = Guid.NewGuid();
        await _writer.CreateAsync(new CreateSecurityRequest(owner, "Equity", Common(symbol, null), JsonSerializer.SerializeToElement(new { shareClass = "Common" }),
            [new(SecurityIdentifierKind.InternalCode, owner.ToString("N"), true, Listed), new(SecurityIdentifierKind.Ticker, symbol, false, start.AddDays(1), start.AddDays(2))],
            Listed, "test", "steward", null, null));
        if (retired)
            await _writer.DeactivateAsync(new(owner, 1, start.AddDays(90), "test", "steward", null, "delisted"));
        var later = await CreateWithSecondaryTickerAsync("Equity", symbol, start.AddDays(60));
        await StoreAsync(later, CorporateActionEventTypes.StockSplit, split: 4m, from: runDate);

        var result = await RunAsync(symbol, runDate, 100m, quantity: 10);

        Input(result).SecurityId.Should().Be(owner);
        result.Snapshots[^1].Positions[symbol].Quantity.Should().Be(10);
    }

    [SecurityMasterDatabaseFact]
    public async Task RunBetweenTwoHolders_IsReplayedAsPlainShares_AndSaysSo()
    {
        // Both were recorded before the run, so the last-day lookup still names the retired one.
        var symbol = "OB" + _tag;
        var retired = await CreateAsync("Equity", symbol, new { shareClass = "Common" });
        await _writer.DeactivateAsync(new(retired, 1, new DateTimeOffset(2015, 1, 1, 0, 0, 0, TimeSpan.Zero), "test", "steward", null, "delisted"));
        await StoreAsync(retired, CorporateActionEventTypes.StockSplit, split: 4m, from: AfterLoad);
        await CreateWithSecondaryTickerAsync("Equity", symbol, new DateTimeOffset(AfterLoad.AddDays(60), TimeOnly.MinValue, TimeSpan.Zero));
        (await _query.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, symbol, null, default, AppliedOn.StartOf(AfterLoad.AddDays(2)).Instant))!
            .SecurityId.Should().Be(retired);

        var result = await RunAsync(symbol, AfterLoad, 100m, quantity: 10);

        Input(result).SecurityId.Should().BeNull();
        result.BiasDisclosure!.Items.Should().ContainSingle(item => item.Code == "security-owner-unknown");
        result.Snapshots[^1].Positions[symbol].Quantity.Should().Be(10);
    }

    [SecurityMasterDatabaseFact]
    public async Task ImportedActions_AreAppliedThroughTheRegisteredEngine_InBothPopulationModes()
    {
        var symbol = "OP" + _tag;
        var id = await ImportAsync("Equity", symbol, new { shareClass = "Common" });
        await StoreAsync(id, CorporateActionEventTypes.Dividend, dividend: 5m);
        await StoreAsync(id, CorporateActionEventTypes.SymbolChange, day: 1);
        WriteBars(symbol, BeforeLoad, 100m, null);
        var services = new ServiceCollection().AddLogging()
            .AddSingleton<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>(_query)
            .AddSingleton<Meridian.Contracts.SecurityMaster.ISecurityResolver>(new SecurityResolver(_store));
        services.AddSecurityMasterContractAdapters().AddMeridianBacktesting();
        await using var host = services.BuildServiceProvider();

        foreach (var explicitPopulation in new[] { false, true })
        {
            var request = Request(symbol, BeforeLoad) with { PopulateAssetEventsFromSecurityMaster = explicitPopulation, AdjustForCorporateActions = false };
            var result = await host.GetRequiredService<Func<BacktestRequest, BacktestEngine>>()(request).RunAsync(request, new BuyOnce(symbol, 1_000));

            result.Snapshots[^1].Cash.Should().Be(1_905_000m, "explicit population: {0}", explicitPopulation);
            result.BiasDisclosure!.Items.Should().ContainSingle(item => item.Code == "symbol-change-not-replayed", "the import knows only the present ticker");
        }
    }

    private Task StoreAsync(Guid id, string type, decimal? dividend = null, decimal? split = null, int day = 2, DateOnly? from = null) =>
        _events.AppendCorporateActionAsync(new CorporateActionDto(Guid.NewGuid(), id, type, (from ?? BeforeLoad).AddDays(day), (from ?? BeforeLoad).AddDays(day),
            dividend, "USD", split, null, null, null, null, null, null));

    // One security only may carry a value as its primary identifier, so a second one holds the ticker as a secondary.
    private async Task<Guid> CreateWithSecondaryTickerAsync(string assetClass, string ticker, DateTimeOffset from)
    {
        var id = Guid.NewGuid();
        object terms = assetClass == "Bond" ? BondTerms("2040-06-15", 5m) : new { shareClass = "Common" };
        await _writer.CreateAsync(new(id, assetClass, Common(ticker, null), JsonSerializer.SerializeToElement(terms),
            [new(SecurityIdentifierKind.InternalCode, id.ToString("N"), true, from), new(SecurityIdentifierKind.Ticker, ticker, false, from)],
            from, "test", "steward", null, null));
        return id;
    }
}
