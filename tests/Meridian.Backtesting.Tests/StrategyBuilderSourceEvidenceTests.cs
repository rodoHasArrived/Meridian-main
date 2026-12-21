using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// A source comparison kept as research evidence. Every bar has the same open, high, low and
/// close, costs are zero and capital is 100,000. The rule puts half the portfolio into X the day
/// after a close below 95 and sells three days later. The order is sized on the close that triggered
/// it, always 80.00 here: 50,000 / 80 = 625 shares, filled at 100.00 the next day, so a trade gains or
/// loses 625 times the move from 100.00 to its exit price.
/// </summary>
public sealed class StrategyBuilderSourceEvidenceTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 9, 0, 0, TimeSpan.Zero);
    private const string AgreementCaveat = "Only daily closes are compared, and agreement between sources does not show that either is correct.";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-builder-source-evidence-{Guid.NewGuid():N}");
    private readonly List<DateOnly> _sessions = Weekdays(new DateOnly(2021, 3, 1), 30);

    public StrategyBuilderSourceEvidenceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task RecordBacktest_RetainsTheVersionOfEachTermReadWhenTheMasterChangesBetweenQueries()
    {
        await StoreAsync("DIP", "ALPHA", AgreedDip());
        var master = new FakeSecurityMaster();
        var id = master.Add("DIP", classification: "Preferred");
        master.WithPreferredTerms(id, 0.0500m, redemptionPrice: 25.125m, version: 7)
            .WithConvertibleTerms(id, 1.5m, 40.75m, version: 8);
        var definition = BuyTheDip() with
        {
            Series =
            [
                new() { Name = "income", Expression = "X.dividend_rate" },
                new() { Name = "redemption", Expression = "X.redemption_price" },
                new() { Name = "ratio", Expression = "X.conversion_ratio" },
                new() { Name = "strike", Expression = "X.conversion_price" }
            ]
        };
        var (service, saved) = await SaveAsync(definition, master);
        var result = await service.RecordAsync("tenant", "company", "researcher", saved.DefinitionId,
            new(StrategyBuilderEvidenceKind.Backtest, saved.Revision, Window()));
        result.Status.Should().Be(StrategyBuilderEvidenceStatus.Recorded, result.Error);
        var reread = await service.GetEvidenceAsync("tenant", "company", saved.DefinitionId, result.Evidence!.EvidenceId);
        reread!.Backtest!.SecurityTermInputs.Should().Equal(
            new StrategyBuilderSecurityTermInput(id, 7, "X", "DIP", "preferredTerms.dividendRate", "dividend_rate", "0.05", 0.05d),
            new StrategyBuilderSecurityTermInput(id, 7, "X", "DIP", "preferredTerms.redemptionPrice", "redemption_price", "25.125", 25.125d),
            new StrategyBuilderSecurityTermInput(id, 8, "X", "DIP", "convertibleTerms.conversionRatio", "conversion_ratio", "1.5", 1.5d),
            new StrategyBuilderSecurityTermInput(id, 8, "X", "DIP", "convertibleTerms.conversionPrice", "conversion_price", "40.75", 40.75d));
    }

    [Theory]
    [InlineData("X.dividend_rate > 0 && X.close < 95", false, 1, true)]
    [InlineData("X.dividend_rate > 0 && X.close < 95", false, 0, null)]
    [InlineData("X.close < 0 && X.dividend_rate > 0", false, 1, false)]
    [InlineData("X.dividend_rate > 0 && X.close < 95", true, 1, false)]
    public async Task RecordBacktest_RetainsOnlyEvaluatedVersionedTerms(string expression, bool overrideRate, long version, bool? expectedRead)
    {
        await StoreAsync("DIP", "ALPHA", AgreedDip());
        var master = new FakeSecurityMaster();
        var securityId = master.Add("DIP", classification: "Preferred");
        master.WithPreferredTerms(securityId, 0.06250000000000000001m, version: version);
        var original = BuyTheDip();
        var definition = original with
        {
            Instruments = [original.Instruments[0] with
            {
                Constants = overrideRate ? new Dictionary<string, double> { ["dividend_rate"] = 0.0625d } : new Dictionary<string, double>()
            }],
            Rules = [original.Rules[0] with { Entry = expression }]
        };
        var (service, saved) = await SaveAsync(definition, master);
        var result = await service.RecordAsync("tenant", "company", "researcher", saved.DefinitionId,
            new(StrategyBuilderEvidenceKind.Backtest, saved.Revision, Window()));
        result.Status.Should().Be(StrategyBuilderEvidenceStatus.Recorded, result.Error);
        // Reading the evidence again after the provider changes must recover the original decimal, revision and engine operand.
        master.WithPreferredTerms(securityId, 0.07m);
        var reread = await service.GetEvidenceAsync("tenant", "company", saved.DefinitionId, result.Evidence!.EvidenceId);
        // A close below 95 causes the original 625-share losing round trip, unless the entry short-circuits first.
        reread!.Backtest!.Summary.NetPnl.Should().Be(expression.StartsWith("X.close < 0", StringComparison.Ordinal) ? 0m : -625m);
        var inputs = reread.Backtest.SecurityTermInputs;
        if (expectedRead is null)
            inputs.Should().BeNull();
        else if (expectedRead.Value)
            inputs.Should().ContainSingle().Which.Should().Be(new StrategyBuilderSecurityTermInput(
                securityId, 1, "X", "DIP", "preferredTerms.dividendRate", "dividend_rate", "0.06250000000000000001", 0.0625d));
        else
            inputs.Should().BeEmpty();
        var foreign = await service.GetEvidenceAsync("tenant", "another-company", saved.DefinitionId, result.Evidence.EvidenceId);
        foreign.Should().BeNull();
    }

    [Fact]
    public async Task Record_WhenTwoSourcesDisputeADipEachWay_KeepsTheCountsAndSigns_AndTheReviewAsksForJudgement()
    {
        // ALPHA closes at 80 on session 10 where BETA closes at 100, so only ALPHA's run buys:
        // 625 shares at 100 on session 11, sold at 99 for a loss of 625. BETA closes at 80 on
        // session 20 where ALPHA closes at 100, so only BETA's run buys: 625 shares at 100 on
        // session 21, sold at 104 for a gain of 2,500. Neither run holds anything with the rules off.
        await StoreAsync("DIP", "ALPHA", DisputedDips(dipFor: "ALPHA"));
        await StoreAsync("DIP", "BETA", DisputedDips(dipFor: "ALPHA"));
        var (service, saved) = await SaveAsync(BuyTheDip());

        var result = await service.RecordAsync("tenant", "company", "researcher", saved.DefinitionId,
            new(StrategyBuilderEvidenceKind.SourceAgreement, saved.Revision, Window(), Note: "Before trusting either vendor."));

        result.Status.Should().Be(StrategyBuilderEvidenceStatus.Recorded, result.Error);
        var record = result.Evidence!;
        record.Kind.Should().Be(StrategyBuilderEvidenceKind.SourceAgreement);
        record.DefinitionRevision.Should().Be(saved.Revision);
        record.Note.Should().Be("Before trusting either vendor.");
        record.SourceAgreement.Should().BeEquivalentTo(
            new StrategyBuilderSourceEvidence(
                10m,
                [
                    new("ALPHA", StrategyBuilderProviderRunStatus.Ran, -625m, -0.00625m, 1, 1, -625m),
                    new("BETA", StrategyBuilderProviderRunStatus.Ran, 2_500m, 0.025m, 1, 1, 2_500m)
                ],
                [
                    // |80 - 100| over their average of 90 is 20 / 90 = 2222.22 basis points, on both disputed days.
                    new("ALPHA", "BETA", StrategyBuilderProviderAgreement.DifferentTrades, 0, 1, 1, 0, 3_125m, 0.03125m, true, true, 30, 2, 0, 0, 2222.22m)
                    {
                        Impact = new(30, 0, 0, 0, 18, new(_sessions[12], 99375m, 100000m),
                            new(_sessions[22], 99375m, 102500m), new(_sessions[^1], 99375m, 102500m),
                            0.00625m, 0m, 2, 2, 4, _sessions[11], 0m, 3125m)
                        {
                            FirstDisputedClose = new(_sessions[10], "X", "DIP", 80m, 100m),
                            FirstOneSidedEntry = new(_sessions[10], "dip", "ALPHA")
                        }
                    }
                ],
                ["ALPHA", "BETA"]),
            options => options.WithStrictOrdering());
        record.Warnings.Should().Contain(warning => warning.Contains("makes money on one source and loses it on another"));
        record.Backtest.Should().BeNull();

        var stored = await File.ReadAllTextAsync(
            Directory.EnumerateFiles(_root, $"evidence-{record.EvidenceId}.json", SearchOption.AllDirectories).Single());
        stored.Should().NotContain("entryDifferences").And.NotContain("largestDifferenceDate", "the per-trade and per-instrument lists are not retained");

        var file = (await service.GetFileAsync("tenant", "company", saved.DefinitionId))!;
        file.UnreadableRecords.Should().Be(0);
        file.Evidence.Should().ContainSingle().Which.Applicability.Should().Be(StrategyBuilderEvidenceApplicability.Current);
        file.Evidence.Single().Record.SourceAgreement!.Comparisons.Single().Impact.Should().Be(record.SourceAgreement!.Comparisons.Single().Impact);

        Line(file).Should().BeEquivalentTo(new
        {
            Mandatory = false,
            Status = StrategyBuilderReadinessStatus.ReviewRequired,
            Detail = "ALPHA and BETA made different trades: 1 trade only ALPHA made, 1 trade only BETA made and 0 both made; "
                + "2 of 30 shared days are disputed at 10 bp. BETA's net result is 3125.00 above ALPHA's. "
                + "One run made money and the other lost it. Widest shared equity gap (second less first) 3125 on 2021-03-31. "
                + "Simulated fills first differ on 2021-03-16. Full-run drawdowns differ or one is unavailable. " + AgreementCaveat,
            EvidenceIds = new[] { record.EvidenceId }
        });
    }

    [Fact]
    public async Task Read_RejectsContradictoryExamplesWithoutHidingIntactOrEarlierRecords()
    {
        var store = new StrategyBuilderEvidenceStore(_root);
        var definition = BuyTheDip();
        var disputed = new StrategyBuilderProviderCloseObservation(_sessions[10], "X", "DIP", 80m, 100m);
        var missing = new StrategyBuilderProviderCloseObservation(_sessions[2], "X", "DIP", 0m, null);
        var entry = new StrategyBuilderProviderEntryObservation(_sessions[10], "dip", "ALPHA");
        var exit = new StrategyBuilderProviderExitObservation("dip", _sessions[20], _sessions[23], "time", null, null);
        var impact = new StrategyBuilderProviderImpact(29, 1, 0, 0, 0, null, null, new(_sessions[^1], 100000m, 100000m),
            0m, 0m, 0, 0, 0, null, 0m, 0m)
        {
            FirstDisputedClose = disputed,
            FirstOneSidedClose = missing,
            FirstOneSidedEntry = entry,
            FirstDifferentExit = exit
        };
        var pair = new StrategyBuilderSourcePairEvidence("ALPHA", "BETA", StrategyBuilderProviderAgreement.DifferentTrades,
            1, 1, 0, 1, 0m, 0m, false, false, 29, 1, 1, 0, 2222.22m)
        { Impact = impact };
        StrategyBuilderEvidenceRecord Record(StrategyBuilderSourcePairEvidence comparison) =>
            new(StrategyBuilderEvidenceStore.NewId(Now), "dip", StrategyDefinitionStore.ComputeRevision(definition),
                StrategyDefinitionStore.ComputeEconomicFingerprint(definition), StrategyBuilderEvidenceKind.SourceAgreement,
                Now, "researcher", Window(), [], Definition: definition, SourceAgreement: new(10m,
                    [new("ALPHA", StrategyBuilderProviderRunStatus.Ran, Entries: 2), new("BETA", StrategyBuilderProviderRunStatus.Ran, Entries: 1)],
                    [comparison]));

        var original = Record(pair);
        await store.AppendEvidenceAsync("tenant", "company", original);
        var directory = Path.GetDirectoryName(Directory.EnumerateFiles(_root, "evidence-*.json", SearchOption.AllDirectories).Single())!;
        var legacy = Record(pair with
        {
            Impact = impact with
            {
                FirstDisputedClose = null,
                FirstOneSidedClose = null,
                FirstOneSidedEntry = null,
                FirstDifferentExit = null
            }
        });
        await store.AppendEvidenceAsync("tenant", "company", legacy);
        var oldJson = await File.ReadAllTextAsync(Path.Combine(directory, $"evidence-{legacy.EvidenceId}.json"));
        oldJson.Should().NotContain("firstDisputedClose").And.NotContain("firstOneSidedClose")
            .And.NotContain("firstOneSidedEntry").And.NotContain("firstDifferentExit");
        StrategyBuilderSourcePairEvidence[] malformed =
        [
            pair with { First = "OTHER" },
            pair with { DisputedDays = 0 },
            pair with { OnlyInFirst = 0 },
            pair with { SharedEntries = 0 },
            pair with { Impact = impact with { FirstDisputedClose = disputed with { FirstClose = null } } },
            pair with { Impact = impact with { FirstDisputedClose = disputed with { FirstClose = 100.001m } } },
            pair with { Impact = impact with { FirstDisputedClose = disputed with { FirstClose = decimal.MaxValue } } },
            pair with { Impact = impact with { FirstDisputedClose = disputed with { Symbol = "OTHER" } } },
            pair with { Impact = impact with { FirstOneSidedClose = missing with { SecondClose = 100m } } },
            pair with { Impact = impact with { FirstOneSidedClose = missing with { FirstClose = null, SecondClose = 0m } } },
            pair with { Impact = impact with { FirstOneSidedEntry = entry with { TakenBy = "OTHER" } } },
            pair with { Impact = impact with { FirstOneSidedEntry = entry with { Date = _sessions[0].AddDays(-1) } } },
            pair with { Impact = impact with { FirstOneSidedEntry = entry with { Rule = "unknown" } } },
            pair with { Impact = impact with { FirstDifferentExit = exit with { FirstExitDate = _sessions[12] } } },
            pair with { Impact = impact with { FirstDifferentExit = exit with { SecondExitDate = exit.FirstExitDate, SecondExitReason = "time" } } }
        ];
        foreach (var invalid in malformed)
        {
            var damaged = Record(invalid);
            var serialized = JsonSerializer.Serialize(damaged, StrategyBuilderJsonContext.Default.StrategyBuilderEvidenceRecord);
            await File.WriteAllTextAsync(Path.Combine(directory, $"evidence-{damaged.EvidenceId}.json"), serialized);
        }

        var records = await store.ReadAsync("tenant", "company", "dip");
        records.Unreadable.Should().Be(malformed.Length);
        records.Evidence.Select(record => record.EvidenceId).Should().BeEquivalentTo(new[] { original.EvidenceId, legacy.EvidenceId });
        var earlier = records.Evidence.Single(record => record.EvidenceId == legacy.EvidenceId);
        earlier.DefinitionRevision.Should().Be(legacy.DefinitionRevision);
        earlier.EconomicFingerprint.Should().Be(legacy.EconomicFingerprint);
        earlier.SourceAgreement!.Comparisons.Single().Impact.Should().Be(legacy.SourceAgreement!.Comparisons.Single().Impact);
        records.Evidence.Single(record => record.EvidenceId == original.EvidenceId).SourceAgreement!.Comparisons.Single().Impact.Should().Be(impact);
    }

    [Fact]
    public async Task Record_WhenTheNamedSourcesAgreeButAStoredSourceWasLeftOut_NeedsReview_AndNamesIt()
    {
        // ALPHA and BETA hold the same closes: one dip on session 10, 625 shares bought at 100 and sold at 99.
        // GAMMA disputes it, and is left out by naming the other two.
        await StoreAsync("DIP", "ALPHA", AgreedDip());
        await StoreAsync("DIP", "BETA", AgreedDip());
        await StoreAsync("DIP", "GAMMA", DisputedDips(dipFor: "NOBODY"));
        var (service, saved) = await SaveAsync(BuyTheDip());

        var result = await service.RecordAsync("tenant", "company", "researcher", saved.DefinitionId,
            new(StrategyBuilderEvidenceKind.SourceAgreement, saved.Revision, Window(), PriceToleranceBasisPoints: 25m, Sources: ["beta", "alpha"]));

        result.Status.Should().Be(StrategyBuilderEvidenceStatus.Recorded, result.Error);
        result.Evidence!.SourceAgreement.Should().BeEquivalentTo(
            new StrategyBuilderSourceEvidence(
                25m,
                [
                    new("ALPHA", StrategyBuilderProviderRunStatus.Ran, -625m, -0.00625m, 1, 1, -625m),
                    new("BETA", StrategyBuilderProviderRunStatus.Ran, -625m, -0.00625m, 1, 1, -625m)
                ],
                [new("ALPHA", "BETA", StrategyBuilderProviderAgreement.Identical, 1, 0, 0, 0, 0m, 0m, false, false, 30, 0, 0, 0, 0m)
                {
                    Impact = new(30, 0, 0, 0, 0, null, null, new(new DateOnly(2021, 4, 9), 99375m, 99375m),
                        0.00625m, 0.00625m, 2, 2, 0, null, 0m, 0m)
                }],
                ["ALPHA", "BETA", "GAMMA"]),
            options => options.WithStrictOrdering());

        // Naming two of three stored sources cannot make the line quiet: the third is on record as not compared.
        var line = Line((await service.GetFileAsync("tenant", "company", saved.DefinitionId))!);
        line.Status.Should().Be(StrategyBuilderReadinessStatus.ReviewRequired);
        line.Detail.Should().Be(
            "ALPHA and BETA made the same 1 trade; 0 of 30 shared days are disputed at 25 bp. The net result is the same. "
            + "GAMMA is stored and was not compared. " + AgreementCaveat);
    }

    [Fact]
    public async Task Record_Same625LossButDifferentInterimMarks_ReopensTheActualPathRiskForReview()
    {
        // Both buy 625 at 100 and exit at 99. One interim mark is 80, so the drawdown is
        // 12,500 instead of 625, a signed BETA less ALPHA gap of -11,875.
        await StoreAsync("DIP", "ALPHA", AgreedDip());
        await StoreAsync("DIP", "BETA", (name, day) => day == 12 ? 80m : AgreedDip()(name, day));
        var (service, saved) = await SaveAsync(BuyTheDip());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = await service.RecordAsync("tenant", "company", "researcher", saved.DefinitionId,
            new(StrategyBuilderEvidenceKind.SourceAgreement, saved.Revision, Window()), timeout.Token);

        result.Status.Should().Be(StrategyBuilderEvidenceStatus.Recorded, result.Error);
        var file = (await service.GetFileAsync("tenant", "company", saved.DefinitionId, ct: timeout.Token))!;
        var evidence = file.Evidence.Single().Record;
        evidence.DefinitionRevision.Should().Be(saved.Revision);
        evidence.SourceAgreement!.DatasetIdentity.Should().BeNull();
        var pair = evidence.SourceAgreement.Comparisons.Single();
        pair.NetPnlDifference.Should().Be(0m);
        pair.Agreement.Should().Be(StrategyBuilderProviderAgreement.Identical, "this field covers decisions and terminal result only");
        pair.Impact.Should().Be(new StrategyBuilderProviderImpact(30, 0, 0, 0, 1,
            new(_sessions[12], 99375, 87500), new(_sessions[12], 99375, 87500), new(_sessions[^1], 99375, 99375),
            0.00625m, 0.125m, 2, 2, 0, null, 0, 0)
        {
            FirstDisputedClose = new(_sessions[12], "X", "DIP", 99m, 80m)
        });
        Line(file).Status.Should().Be(StrategyBuilderReadinessStatus.ReviewRequired);
        Line(file).Mandatory.Should().BeFalse();
        Line(file).Detail.Should().Contain("-11875 on 2021-03-17");
    }

    [Fact]
    public async Task Record_SealedHistoryRetainsTheDataset_AndRefusesAnAlteredPartition()
    {
        await StoreAsync("DIP", "ALPHA", AgreedDip());
        await StoreAsync("DIP", "BETA", AgreedDip());
        var manifest = await new FileResearchWorkingSetStore(new StorageOptions { RootPath = _root })
            .SealAsync(new ResearchWorkingSetRequest("Two sources", ["DIP"], _sessions[0], _sessions[^1]), "researcher");
        var (service, saved) = await SaveAsync(BuyTheDip());
        var request = new StrategyBuilderRecordEvidenceRequest(StrategyBuilderEvidenceKind.SourceAgreement,
            saved.Revision, Window() with { WorkingSetId = manifest.WorkingSetId });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = await service.RecordAsync("tenant", "company", "researcher", saved.DefinitionId, request, timeout.Token);
        result.Status.Should().Be(StrategyBuilderEvidenceStatus.Recorded, result.Error);
        result.Evidence!.SourceAgreement!.Comparisons.Should().ContainSingle();

        await StoreAsync("DIP", "BETA", DisputedDips("ALPHA"));
        var changed = await service.RecordAsync("tenant", "company", "researcher", saved.DefinitionId, request, timeout.Token);
        changed.Status.Should().Be(StrategyBuilderEvidenceStatus.Refused);
        var file = (await service.GetFileAsync("tenant", "company", saved.DefinitionId, ct: timeout.Token))!;
        file.Evidence.Should().ContainSingle().Which.Record.SourceAgreement!.DatasetIdentity.Should().Be(manifest.DatasetIdentity);
    }

    [Fact]
    public async Task Record_WithOneStoredSource_IsKept_AndTheReviewSaysTheComparisonCouldNotBeMade()
    {
        await StoreAsync("DIP", "ALPHA", AgreedDip());
        var (service, saved) = await SaveAsync(BuyTheDip());

        var result = await service.RecordAsync("tenant", "company", "researcher", saved.DefinitionId,
            new(StrategyBuilderEvidenceKind.SourceAgreement, saved.Revision, Window()));

        result.Status.Should().Be(StrategyBuilderEvidenceStatus.Recorded, result.Error);
        var study = result.Evidence!.SourceAgreement!;
        study.Sources.Should().ContainSingle().Which.Should().Be(
            new StrategyBuilderSourceRunEvidence("ALPHA", StrategyBuilderProviderRunStatus.Ran, -625m, -0.00625m, 1, 1, -625m));
        study.Comparisons.Should().BeEmpty();
        result.Evidence.Warnings.Should().Contain(warning => warning.Contains("came from ALPHA") && warning.Contains("nothing to compare"));

        var line = Line((await service.GetFileAsync("tenant", "company", saved.DefinitionId))!);
        line.Status.Should().Be(StrategyBuilderReadinessStatus.ReviewRequired, "one source is not agreement between sources");
        line.Detail.Should().Be(
            "The comparison ran on one source only (ALPHA), so the result's dependence on its data source cannot be assessed. "
            + "This is not agreement between sources.");
    }

    [Theory]
    [InlineData("unknown-source", "GAMMA")]
    [InlineData("blank-source", "at least one source")]
    [InlineData("tolerance", "tolerance")]
    [InlineData("no-bars", "no trading days")]
    public async Task Record_WhenTheStudyIsRefused_KeepsNothing(string fault, string wording)
    {
        await StoreAsync("DIP", "ALPHA", AgreedDip());
        await StoreAsync("DIP", "BETA", AgreedDip());
        var (service, saved) = await SaveAsync(BuyTheDip());
        var request = new StrategyBuilderRecordEvidenceRequest(StrategyBuilderEvidenceKind.SourceAgreement, saved.Revision, Window());
        request = fault switch
        {
            "unknown-source" => request with { Sources = ["ALPHA", "GAMMA"] },
            "blank-source" => request with { Sources = [] },
            "tolerance" => request with { PriceToleranceBasisPoints = -1m },
            // The stored bars are from March 2021; nothing trades in 2001.
            _ => request with { Backtest = Window() with { From = new DateOnly(2001, 1, 2), To = new DateOnly(2001, 3, 1) } }
        };

        var result = await service.RecordAsync("tenant", "company", "researcher", saved.DefinitionId, request);

        result.Status.Should().Be(StrategyBuilderEvidenceStatus.Refused);
        result.Evidence.Should().BeNull();
        result.Error.Should().NotBeNullOrWhiteSpace().And.Contain(wording);
        Directory.Exists(Path.Combine(_root, "strategies", "builder-research")).Should().BeFalse("a refused request keeps nothing");
    }

    private static StrategyBuilderReadinessRequirement Line(StrategyBuilderResearchFile file) =>
        file.Review.Requirements.Single(requirement => requirement.Id == "source-agreement");

    /// <summary>
    /// 100 throughout, except: session 10 closes at 80 for <paramref name="dipFor"/> only, sessions
    /// 12 to 16 close at 99, session 20 closes at 80 for every other source, and sessions 22 onward
    /// close at 104. Sessions 11 and 21, where a dip is bought, close at 100.
    /// </summary>
    private static Func<string, int, decimal> DisputedDips(string dipFor) => (source, session) => session switch
    {
        10 => source == dipFor ? 80m : 100m,
        >= 12 and <= 16 => 99m,
        20 => source == dipFor ? 100m : 80m,
        >= 22 => 104m,
        _ => 100m
    };

    /// <summary>The series ALPHA has in <see cref="DisputedDips"/>, for every source: one dip, on session 10.</summary>
    private static Func<string, int, decimal> AgreedDip() => (_, session) => DisputedDips("ALPHA")("ALPHA", session);

    private static StrategyDefinition BuyTheDip() => new()
    {
        Name = "Buy the dip",
        Instruments = [new() { Alias = "X", Symbol = "DIP" }],
        Rules =
        [
            new()
            {
                Name = "dip",
                Entry = "X.close < 95",
                Notional = "0.5 * portfolio_value",
                Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
                Exits = [new() { Reason = "time", When = "holding_days >= 3" }]
            }
        ]
    };

    private StrategyBuilderBacktestRequest Window() =>
        new(null, _sessions[0], _sessions[^1], InitialCash: 100_000m, MaxParticipationRate: 0m, CommissionPerShare: 0m, CommissionMinimum: 0m,
            SlippageBasisPoints: 0m, CorporateActions: StrategyBuilderCorporateActionSource.CashEventsOnly);

    private async Task<(StrategyBuilderEvidenceService Service, StrategyBuilderSavedDefinition Saved)> SaveAsync(StrategyDefinition definition, FakeSecurityMaster? master = null)
    {
        var clock = new FixedClock(Now);
        var definitions = new StrategyDefinitionStore(_root, clock);
        var backtests = new StrategyBuilderBacktestService(
            _ => new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_root, new StorageOptions())), _root, new StrategyBuilderReferenceService(master));
        var service = new StrategyBuilderEvidenceService(
            definitions, new StrategyBuilderEvidenceStore(_root), backtests, new StrategyBuilderResearchService(backtests), clock);
        var (status, saved) = await definitions.SaveAsync("tenant", "company", "researcher", definition, null, null);
        status.Should().Be(StrategyDefinitionSaveStatus.Saved);
        return (service, saved!);
    }

    /// <summary>Stores one source's daily bars beside whatever the symbol already has.</summary>
    private async Task StoreAsync(string symbol, string source, Func<string, int, decimal> close)
    {
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var i = 0; i < _sessions.Count; i++)
        {
            var price = close(source, i);
            csv.Append(CultureInfo.InvariantCulture, $"{_sessions[i]:yyyy-MM-dd},{price},{price},{price},{price},1000000\n");
        }

        using var reader = new StringReader(csv.ToString());
        var bars = CsvHistoricalBarImporter.Parse(reader, symbol, source, HistoricalPriceBasis.Raw);
        var directory = Path.Combine(_root, symbol, "HistoricalBar");
        Directory.CreateDirectory(directory);
        var lines = bars.Select(bar => JsonSerializer.Serialize(
            MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, source, bar.SequenceNumber),
            MarketDataJsonContext.HighPerformanceOptions));
        await File.WriteAllLinesAsync(Path.Combine(directory, $"bars_{source.ToLowerInvariant()}_{_sessions[0]:yyyy-MM-dd}.jsonl"), lines);
    }

    private static List<DateOnly> Weekdays(DateOnly start, int count)
    {
        var days = new List<DateOnly>(count);
        for (var date = start; days.Count < count; date = date.AddDays(1))
        {
            if (date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                days.Add(date);
        }

        return days;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
