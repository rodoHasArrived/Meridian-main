using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.StrategyBuilder;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Trying many ideas on one stretch of history uses that history up. These tests hold the notice to
/// what was tried under other definitions: shared instruments and shared days count, anything else
/// does not, and variants counted before windows were noted are unknown rather than absent.
/// </summary>
public sealed class StrategyBuilderWindowUseTests : IDisposable
{
    private const string Tenant = "tenant";
    private const string Company = "company";
    private static readonly DateOnly From = new(2021, 1, 1);
    private static readonly DateOnly To = new(2021, 6, 30);
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-window-use-").FullName;
    private readonly StrategyBuilderTrialLedger _ledger;

    public StrategyBuilderWindowUseTests() => _ledger = new StrategyBuilderTrialLedger(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task WindowUse_CountsOtherDefinitionsThatShareAnInstrumentAndADay()
    {
        await TryAsync("dip", Use(["SPY"], From, To), 1, 2);
        await TryAsync("carry", Use(["QQQ", "SPY"], To, To.AddYears(1)), 3, 4, 5);
        await TryAsync("later", Use(["SPY"], To.AddDays(1), To.AddYears(1)), 6);
        await TryAsync("bonds", Use(["TLT"], From, To), 7);
        await TryAsync("mine", Use(["SPY"], From, To), 8);
        await TryAsync("elsewhere", Use(["SPY"], From, To), [9], tenant: "other-tenant");

        var use = await _ledger.ReadWindowUseAsync(Tenant, Company, "mine", Use(["SPY"], From, To));

        use.Should().Be(new StrategyBuilderWindowUse(2, 5, 0, 0, 0));
    }

    [Fact]
    public async Task WindowUse_RepeatedVariantsAndSeveralWindows_AreNotCountedTwice()
    {
        await TryAsync("dip", Use(["SPY"], From, To), 1, 2);
        await TryAsync("dip", Use(["SPY"], From, To), 2, 3);
        await TryAsync("dip", Use(["SPY"], To.AddDays(1), To.AddDays(30)), 4);

        var use = await _ledger.ReadWindowUseAsync(Tenant, Company, "mine", Use(["SPY"], From, To));

        use.Should().Be(new StrategyBuilderWindowUse(1, 3, 0, 0, 0));
        (await _ledger.ReadAsync(Tenant, Company, "dip")).DistinctTrials.Should().Be(4);
    }

    [Fact]
    public async Task WindowUse_VariantsCountedWithoutAWindow_AreUnknownNotAbsent()
    {
        await TryAsync("old", null, 1, 2);
        await TryAsync("old", Use(["SPY"], From, To), 3);
        await TryAsync("broken", Use(["SPY"], From, To), 4);
        var broken = Directory.GetFiles(_root, "broken.json", SearchOption.AllDirectories).Single();
        await File.WriteAllTextAsync(broken, "{ not json");

        var use = await _ledger.ReadWindowUseAsync(Tenant, Company, "mine", Use(["SPY"], From, To));

        use.Should().Be(new StrategyBuilderWindowUse(1, 1, 1, 2, 1));
    }

    [Fact]
    public async Task WindowUse_WithNoOtherDefinition_IsNull()
    {
        (await _ledger.ReadWindowUseAsync(Tenant, Company, "mine", Use(["SPY"], From, To))).Should().BeNull();
        await TryAsync("mine", Use(["SPY"], From, To), 1);
        (await _ledger.ReadWindowUseAsync(Tenant, Company, "mine", Use(["SPY"], From, To))).Should().BeNull();
    }

    [Fact]
    public async Task Ledger_WrittenBeforeWindowsWereNoted_StillReads()
    {
        await TryAsync("old", null, 1, 2);
        var path = Directory.GetFiles(_root, "old.json", SearchOption.AllDirectories).Single();

        JsonDocument.Parse(await File.ReadAllTextAsync(path)).RootElement.TryGetProperty("uses", out _).Should().BeFalse();
        (await _ledger.CountAsync(Tenant, Company, "old")).Should().Be(2);
        (await _ledger.CountAsync(Tenant, Company, "never-run")).Should().Be(0);
        await File.WriteAllTextAsync(path, "{ not json");
        (await _ledger.CountAsync(Tenant, Company, "old")).Should().BeNull("a count that cannot be read is unknown");
    }

    private static StrategyBuilderTrialUse Use(string[] symbols, DateOnly from, DateOnly to) => new(symbols, from, to, 0);

    private Task TryAsync(string definitionId, StrategyBuilderTrialUse? use, params int[] variants) => TryAsync(definitionId, use, variants, Tenant);

    private async Task TryAsync(string definitionId, StrategyBuilderTrialUse? use, int[] variants, string tenant) =>
        (await _ledger.RecordAsync(tenant, Company, definitionId, StrategyBuilderTrialSource.Backtest,
            [.. variants.Select(variant => variant.ToString("D32", System.Globalization.CultureInfo.InvariantCulture))], use: use)).Should().BeTrue();
}
