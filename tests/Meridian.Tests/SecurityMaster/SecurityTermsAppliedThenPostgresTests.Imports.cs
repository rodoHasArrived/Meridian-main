using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Backtesting;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Securities created by the real import service, which dates the security and every identifier from the load.
/// A replay of earlier years must still know what they are.
/// </summary>
public sealed partial class SecurityTermsAppliedThenPostgresTests
{
    [SecurityMasterDatabaseFact]
    public async Task ImportedBond_CostsPercentOfPar_BeforeAndAfterTheLoad()
    {
        var symbol = "IB" + _tag;
        var id = await ImportAsync("Bond", symbol, BondTerms("2040-06-15", 5m));

        var (before, after) = (await RunAsync(symbol, BeforeLoad, 98m), await RunAsync(symbol, AfterLoad, 98m));

        foreach (var result in new[] { before, after })
        {
            (2_000_000m - result.Snapshots[^1].Cash).Should().Be(9_800m, "10,000 face at 98 is not 10,000 shares at $98");
            Input(result).SecurityId.Should().Be(id);
            Input(result).LotUnit.Should().Be(SecurityLotUnitKind.FaceValue);
            result.BiasDisclosure!.SymbolsMissingFromSecurityMaster.Should().BeEmpty();
        }

        Input(before).TermsRecordedLater!.Basis.ToString().Should().Be("EarliestRecorded");
        Input(after).TermsRecordedLater.Should().BeNull();
        before.BiasDisclosure!.Items.Should().ContainSingle(item => item.Code == "security-terms-recorded-later");
        await FluentActions.Awaiting(() => RunAsync(symbol, BeforeLoad, 98m, strict: true)).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*not recorded by*");
        await using var host = Host();
        var report = await host.GetRequiredService<Meridian.Contracts.Services.IBacktestPreflightService>()
            .RunAsync(new BacktestPreflightRequestDto(BeforeLoad, BeforeLoad.AddDays(2), _root, [symbol]));
        report.Checks.Single(check => check.Name == "Instrument Support").Should().Match<BacktestPreflightCheckResultDto>(check =>
            check.Status == BacktestPreflightCheckStatusDto.Passed && check.Details!["termsRecordedLaterSymbols"] == symbol);
    }

    [SecurityMasterDatabaseFact]
    public async Task ImportedEquity_WithAnApprovedHistoricalTickerWindow_CanBeReplayed()
    {
        var symbol = "IE" + _tag;
        var id = await ImportAsync("Equity", symbol, new { shareClass = "Common" });
        // What the governed historical-identifier-window route publishes: only the identifier is dated back.
        await _writer.AmendTermsAsync(new(id, 1, null, null,
            [new(SecurityIdentifierKind.Ticker, symbol, false, new DateTimeOffset(2015, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero))],
            [], DateTimeOffset.UtcNow,
            "test", "steward", null, "approved historical window"));

        var result = await RunAsync(symbol, BeforeLoad, 100m, quantity: 10);

        result.Snapshots[^1].Positions[symbol].Quantity.Should().Be(10);
        Input(result).WindowOwnerId.Should().Be(id);
        Input(result).TermsRecordedLater!.Basis.ToString().Should().Be("EarliestRecorded");
    }

    [SecurityMasterDatabaseFact]
    public async Task ImportedSplitAndMerger_AreAppliedToAReplayBeforeTheLoad()
    {
        var (split, target, acquirer) = ("IS" + _tag, "IT" + _tag, "IA" + _tag);
        var splitId = await ImportAsync("Equity", split, new { shareClass = "Common" });
        await _events.AppendCorporateActionAsync(new CorporateActionDto(Guid.NewGuid(), splitId, CorporateActionEventTypes.StockSplit, BeforeLoad.AddDays(2),
            null, null, null, 4m, null, null, null, null, null, null));
        var targetId = await ImportAsync("Equity", target, new { shareClass = "Common" });
        var acquirerId = await ImportAsync("Equity", acquirer, new { shareClass = "Common" });
        await _events.AppendCorporateActionAsync(new CorporateActionDto(Guid.NewGuid(), targetId, CorporateActionEventTypes.MergerAbsorption, BeforeLoad.AddDays(2),
            null, null, null, null, null, null, acquirerId, 2m, null, null));

        (await RunAsync(split, BeforeLoad, 400m, quantity: 10, splitTo: 100m)).Snapshots[^1].Positions[split].Quantity.Should().Be(40);

        WriteBars(acquirer, BeforeLoad, 50m, null);
        var merged = await RunAsync(target, BeforeLoad, 100m, quantity: 10);
        merged.Snapshots[^1].Positions[acquirer].Quantity.Should().Be(20, "the acquirer was imported too, and its ticker is dated from the load");
        merged.BiasDisclosure!.SymbolsMissingFromSecurityMaster.Should().BeEmpty();
    }

    [SecurityMasterDatabaseFact]
    public async Task OwnerRecordedBeforeTheRunEnded_IsNotReportedLate_WhenTheTickerWasReusedAfterwards()
    {
        // Recorded now; the run ends later, and the ticker passes on after the run started.
        var symbol = "RU" + _tag;
        var transfer = new DateTimeOffset(AfterLoad.AddDays(1), TimeOnly.MinValue, TimeSpan.Zero);
        var owner = Guid.NewGuid();
        await _writer.CreateAsync(new CreateSecurityRequest(owner, "Bond", Common(symbol, null), JsonSerializer.SerializeToElement(BondTerms("2040-06-15", 5m)),
            [new(SecurityIdentifierKind.InternalCode, owner.ToString("N"), true, Listed), new(SecurityIdentifierKind.Ticker, symbol, false, Listed, transfer)],
            Listed, "test", "steward", null, null));
        await CreateAsync("Equity", symbol, new { }, transfer.AddDays(30));

        var result = await RunAsync(symbol, AfterLoad, 98m, strict: true);

        Input(result).SecurityId.Should().Be(owner);
        Input(result).TermsRecordedLater.Should().BeNull();
        (2_000_000m - result.Snapshots[^1].Cash).Should().Be(9_800m);
    }

    [SecurityMasterDatabaseFact]
    public async Task Universe_SaysThatALoadDateIsNotAListingDate()
    {
        await ImportAsync("Equity", "IU" + _tag, new { shareClass = "Common" });

        var page = await _query.ReadUniverseAsync(new(AppliedOn.StartOf(BeforeLoad), KnownOn.Now(), Take: 1));

        page.Limitations.Should().Contain(text => text.Contains("bulk import") && text.Contains(nameof(SecurityUniverseExclusionReason.NotYetActive)));
    }

    private async Task<Guid> ImportAsync(string assetClass, string ticker, object terms)
    {
        var row = new CreateSecurityRequest(Guid.NewGuid(), assetClass, Common(ticker, null), JsonSerializer.SerializeToElement(terms),
            [new(SecurityIdentifierKind.Ticker, ticker, true, Listed)], Listed, "file", "file", null, null);
        var result = await new SecurityMasterImportService(_writer, new SecurityMasterCsvParser(), NullLogger<SecurityMasterImportService>.Instance)
            .ImportAsync(JsonSerializer.Serialize(new List<CreateSecurityRequest> { row }, SecurityMasterJsonContext.Default.ListCreateSecurityRequest), ".json", "ops");
        result.Errors.Should().BeEmpty();
        return result.Rows!.Single().SecurityId!.Value;
    }
}
