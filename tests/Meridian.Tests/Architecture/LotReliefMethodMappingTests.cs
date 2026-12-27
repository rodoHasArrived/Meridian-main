using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.Api;
using Meridian.Execution.TaxLotAccounting;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Tests.Architecture;

/// <summary>
/// Five enums express lot relief. Their members are persisted, so they are never deleted or
/// renumbered; instead each engine-local enum maps explicitly to the canonical
/// <see cref="OpenLotReliefMethod"/> and declares its engine's support. These tests fail when any
/// of the five gains, loses, or renumbers a member without the mapping being updated.
/// </summary>
public sealed class LotReliefMethodMappingTests
{
    private sealed record EngineVocabulary(
        string Name,
        Type EnumType,
        Func<Enum, OpenLotReliefMethod> ToRelief,
        Func<OpenLotReliefMethod, (bool Mapped, Enum? Value)> FromRelief,
        Func<OpenLotReliefMethod, LotReliefMethodSupport> Support);

    private static readonly EngineVocabulary[] Vocabularies =
    [
        new("backtest", typeof(LotSelectionMethod),
            static value => ((LotSelectionMethod)value).ToReliefMethod(),
            static method => LotSelectionMethodMapping.TryFromReliefMethod(method, out var result) ? (true, result) : (false, null),
            LotSelectionMethodMapping.BacktestSupport),
        new("tax-lot selectors", typeof(TaxLotAccountingMethod),
            static value => ((TaxLotAccountingMethod)value).ToReliefMethod(),
            static method => TaxLotAccountingMethodMapping.TryFromReliefMethod(method, out var result) ? (true, result) : (false, null),
            TaxLotAccountingMethodMapping.SelectorSupport),
        new("paper position", typeof(PositionLotSelectionMethod),
            static value => ((PositionLotSelectionMethod)value).ToReliefMethod(),
            static method => PositionLotSelectionMethodMapping.TryFromReliefMethod(method, out var result) ? (true, result) : (false, null),
            PaperPositionLotReliefSupport.For),
        new("ledger projector", typeof(LedgerTaxLotReliefMethod),
            static value => ((LedgerTaxLotReliefMethod)value).ToReliefMethod(),
            static method => LedgerTaxLotReliefMethodMapping.TryFromReliefMethod(method, out var result) ? (true, result) : (false, null),
            LedgerTaxLotReliefMethodMapping.ProjectorSupport),
    ];

    public static TheoryData<string> VocabularyNames()
    {
        var data = new TheoryData<string>();
        foreach (var vocabulary in Vocabularies)
            data.Add(vocabulary.Name);
        return data;
    }

    private static EngineVocabulary Vocabulary(string name) => Vocabularies.Single(item => item.Name == name);

    [Fact]
    public void PersistedMemberNamesAndValues_AreUnchanged()
    {
        Members<OpenLotReliefMethod>().Should().Equal(
            ("Fifo", 0), ("Lifo", 1), ("Hifo", 2), ("SpecificId", 3), ("AverageCost", 4));
        Members<LotSelectionMethod>().Should().Equal(("Fifo", 0), ("Lifo", 1), ("Hifo", 2), ("SpecificId", 3));
        Members<TaxLotAccountingMethod>().Should().Equal(("Fifo", 0), ("Lifo", 1), ("Hifo", 2), ("SpecificId", 3));
        Members<PositionLotSelectionMethod>().Should().Equal(("Fifo", 0), ("Lifo", 1), ("Hifo", 2), ("SpecificId", 3));
        Members<LedgerTaxLotReliefMethod>().Should().Equal(
            ("Fifo", 0), ("Lifo", 1), ("Hifo", 2), ("SpecificId", 3), ("AverageCost", 4));
    }

    [Theory]
    [MemberData(nameof(VocabularyNames))]
    public void EveryEngineMember_MapsToTheSameNamedCanonicalMethod_AndRoundTrips(string name)
    {
        var vocabulary = Vocabulary(name);

        foreach (Enum member in Enum.GetValues(vocabulary.EnumType))
        {
            var canonical = vocabulary.ToRelief(member);

            canonical.ToString().Should().Be(member.ToString(), $"{vocabulary.Name} {member} should map by meaning, not position");
            var (mapped, back) = vocabulary.FromRelief(canonical);
            mapped.Should().BeTrue($"{vocabulary.Name} {member} maps to {canonical}, which must map back");
            back.Should().Be(member);
        }
    }

    [Theory]
    [MemberData(nameof(VocabularyNames))]
    public void EveryCanonicalMethod_HasADeclaredSupportThatMatchesTheMapping(string name)
    {
        var vocabulary = Vocabulary(name);

        foreach (var method in Enum.GetValues<OpenLotReliefMethod>())
        {
            var support = vocabulary.Support(method);
            var (mapped, value) = vocabulary.FromRelief(method);

            if (support == LotReliefMethodSupport.Unsupported)
            {
                mapped.Should().BeFalse($"{vocabulary.Name} declares {method} unsupported, so it cannot have a member for it");
                continue;
            }

            mapped.Should().BeTrue($"{vocabulary.Name} declares {method} {support}, so it needs a member for it");
            vocabulary.ToRelief(value!).Should().Be(method);
        }
    }

    [Fact]
    public void DeclaredSupport_RecordsTheKnownFallbacksAndGaps()
    {
        LotSelectionMethodMapping.BacktestSupport(OpenLotReliefMethod.SpecificId).Should().Be(LotReliefMethodSupport.FifoFallback);
        PaperPositionLotReliefSupport.For(OpenLotReliefMethod.SpecificId).Should().Be(LotReliefMethodSupport.FifoFallback);
        TaxLotAccountingMethodMapping.SelectorSupport(OpenLotReliefMethod.SpecificId).Should().Be(LotReliefMethodSupport.Supported);
        LedgerTaxLotReliefMethodMapping.ProjectorSupport(OpenLotReliefMethod.SpecificId).Should().Be(LotReliefMethodSupport.Supported);

        // Only the ledger projector pools basis; the engine-local vocabularies cannot express it.
        LedgerTaxLotReliefMethodMapping.ProjectorSupport(OpenLotReliefMethod.AverageCost).Should().Be(LotReliefMethodSupport.Supported);
        foreach (var vocabulary in Vocabularies.Where(static item => item.EnumType != typeof(LedgerTaxLotReliefMethod)))
            vocabulary.Support(OpenLotReliefMethod.AverageCost).Should().Be(LotReliefMethodSupport.Unsupported, vocabulary.Name);
    }

    [Fact]
    public void UndefinedValues_AreRefusedRatherThanSilentlyMapped()
    {
        const int undefined = 99;

        var fromBacktest = () => ((LotSelectionMethod)undefined).ToReliefMethod();
        var fromTaxLot = () => ((TaxLotAccountingMethod)undefined).ToReliefMethod();
        var fromPosition = () => ((PositionLotSelectionMethod)undefined).ToReliefMethod();
        var toBacktest = () => LotSelectionMethodMapping.TryFromReliefMethod((OpenLotReliefMethod)undefined, out _);
        var support = () => PaperPositionLotReliefSupport.For((OpenLotReliefMethod)undefined);
        var fromLedger = () => ((LedgerTaxLotReliefMethod)undefined).ToReliefMethod();
        var toLedger = () => LedgerTaxLotReliefMethodMapping.TryFromReliefMethod((OpenLotReliefMethod)undefined, out _);
        var ledgerSupport = () => LedgerTaxLotReliefMethodMapping.ProjectorSupport((OpenLotReliefMethod)undefined);

        fromBacktest.Should().Throw<ArgumentOutOfRangeException>();
        fromTaxLot.Should().Throw<ArgumentOutOfRangeException>();
        fromPosition.Should().Throw<ArgumentOutOfRangeException>();
        toBacktest.Should().Throw<ArgumentOutOfRangeException>();
        support.Should().Throw<ArgumentOutOfRangeException>();
        fromLedger.Should().Throw<ArgumentOutOfRangeException>();
        toLedger.Should().Throw<ArgumentOutOfRangeException>();
        ledgerSupport.Should().Throw<ArgumentOutOfRangeException>();
    }

    private static (string Name, int Value)[] Members<TEnum>()
        where TEnum : struct, Enum =>
        Enum.GetValues<TEnum>().Select(static value => (value.ToString(), Convert.ToInt32(value))).ToArray();
}
