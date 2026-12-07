using FluentAssertions;
using Meridian.Infrastructure.Utilities;
using Xunit;

namespace Meridian.Tests.Infrastructure;

public sealed class PreferredSeriesSymbolTests
{
    [Theory]
    [InlineData("ABR-PD", PreferredSymbolConvention.Canonical)]
    [InlineData("ABR-D", PreferredSymbolConvention.NasdaqIntegrated)]
    [InlineData("ABRpD", PreferredSymbolConvention.Cqs)]
    [InlineData("ABR$D", PreferredSymbolConvention.Act)]
    [InlineData("ABR PRD", PreferredSymbolConvention.InteractiveBrokers)]
    [InlineData("ABR PR D", PreferredSymbolConvention.InteractiveBrokers)]
    public void Every_source_form_of_one_series_resolves_to_the_same_root_and_series(string symbol, PreferredSymbolConvention convention)
    {
        PreferredSeriesSymbol.TryParse(symbol, convention, out var series).Should().BeTrue();

        series.Root.Should().Be("ABR");
        series.Series.Should().Be("D");
        series.ToString().Should().Be("ABR-PD");
    }

    [Fact]
    public void A_series_renders_in_each_source_convention()
    {
        var series = PreferredSeriesSymbol.Create("bac", "m");

        series.Format(PreferredSymbolConvention.Canonical).Should().Be("BAC-PM");
        series.Format(PreferredSymbolConvention.NasdaqIntegrated).Should().Be("BAC-M");
        series.Format(PreferredSymbolConvention.Cqs).Should().Be("BACpM");
        series.Format(PreferredSymbolConvention.Act).Should().Be("BAC$M");
        series.Format(PreferredSymbolConvention.InteractiveBrokers).Should().Be("BAC PRM");
    }

    [Theory]
    [InlineData("BRK-B")]
    [InlineData("BF-B")]
    public void A_class_share_in_dash_form_is_never_inferred_to_be_a_preferred(string symbol)
    {
        PreferredSeriesSymbol.TryParseUnambiguous(symbol, out var convention, out _).Should().BeFalse();
        convention.Should().BeNull();
    }

    [Theory]
    [InlineData("PCG-PA", PreferredSymbolConvention.Canonical)]
    [InlineData("PCGpA", PreferredSymbolConvention.Cqs)]
    [InlineData("PCG$A", PreferredSymbolConvention.Act)]
    [InlineData("PCG PRA", PreferredSymbolConvention.InteractiveBrokers)]
    public void Unambiguous_forms_report_the_convention_they_were_written_in(string symbol, PreferredSymbolConvention expected)
    {
        PreferredSeriesSymbol.TryParseUnambiguous(symbol, out var convention, out var series).Should().BeTrue();

        convention.Should().Be(expected);
        series.ToString().Should().Be("PCG-PA");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("AAPL")]
    [InlineData("ABRPD")]
    [InlineData("abrpd")]
    [InlineData("ABR$")]
    [InlineData("ABR-PABC")]
    public void Ordinary_or_malformed_symbols_are_not_preferred_series(string? symbol)
    {
        PreferredSeriesSymbol.TryParseUnambiguous(symbol, out _, out _).Should().BeFalse();
    }

    [Fact]
    public void Cqs_marker_is_case_sensitive_so_an_uppercase_P_is_not_read_as_a_series()
    {
        PreferredSeriesSymbol.TryParse("ABRPD", PreferredSymbolConvention.Cqs, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("", "A")]
    [InlineData("ABR", "")]
    [InlineData("ABR1", "A")]
    [InlineData("ABR", "ABC")]
    public void Create_rejects_invalid_parts(string root, string series)
    {
        var act = () => PreferredSeriesSymbol.Create(root, series);

        act.Should().Throw<ArgumentException>();
    }
}
