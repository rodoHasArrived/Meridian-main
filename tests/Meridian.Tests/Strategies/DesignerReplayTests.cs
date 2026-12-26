using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Live.Designer;
using Meridian.Strategies.Services;

namespace Meridian.Tests.Strategies;

public sealed class DesignerReplayTests
{
    private readonly StrategyDesignService _service = new();

    private DesignerReplayRequest Fixture()
    {
        var document = _service.GetTemplates().Single(t => t.TemplateId == "staged-rotation").Document;
        int[] days = [5, 6, 7, 8, 9, 12, 13, 14, 15];
        decimal[] aaa = [100, 100, 100, 100, 100, 105, 100, 100, 100];
        decimal[] bbb = [50, 50, 50, 50, 50, 60, 55, 49, 48];
        return new(document, 10000, days.Select((day, i) => new DesignerSession(new(2026, 1, day),
            new Dictionary<string, decimal> { ["BBB"] = bbb[i], ["AAA"] = aaa[i] })).ToArray());
    }

    [Fact]
    public void Warmup_rank_next_mark_fill_hold_exit_and_pnl_are_causal()
    {
        var result = DesignerReplay.Run(_service, Fixture());
        result.Error.Should().BeNull();
        var rows = result.Rows;
        rows.Take(5).SelectMany(r => r.Orders).Should().BeEmpty();
        rows[5].Decisions.Should().Contain(new DesignerDecision("BBB", "strength", "0.2"));
        rows[5].Orders.Should().Equal(new DesignerOrder("BBB", 33, null, "pending"));
        rows[6].Orders.Should().Equal(new DesignerOrder("BBB", 33, 55, "filled"));
        rows[6].Cash.Should().Be(8185);
        rows[6].Decisions.Should().Contain(new DesignerDecision("BBB", "retain", "pass"));
        rows[7].Holdings["BBB"].Should().Be(33);
        rows[7].Orders.Should().Equal(new DesignerOrder("BBB", -33, null, "pending"));
        rows[8].Equity.Should().Be(9769);
        rows[8].Holdings.Should().BeEmpty();
    }

    [Fact]
    public void Roundtrip_and_variant_hashes_distinguish_inputs_from_rules()
    {
        var request = Fixture();
        var baseline = DesignerReplay.Run(_service, request);
        var restored = JsonSerializer.Deserialize<DesignerReplayRequest>(JsonSerializer.Serialize(request))!;
        DesignerReplay.Run(_service, restored).Should().BeEquivalentTo(baseline);
        var prefix = DesignerReplay.Run(_service, request with { Sessions = request.Sessions.Take(6).ToArray() });
        prefix.Rows.Should().BeEquivalentTo(baseline.Rows.Take(6));
        prefix.Revision.Should().Be(baseline.Revision);
        prefix.InputHash.Should().NotBe(baseline.InputHash);
        var variant = DesignerReplay.Run(_service, Replace(request, "cap", "PORTFOLIO_WEIGHT <= 0.10"));
        variant.Revision.Should().NotBe(baseline.Revision);
        variant.Rows[5].Decisions.Should().Contain(new DesignerDecision("BBB", "cap", "projected fail"));
        variant.Rows.SelectMany(r => r.Orders).Should().BeEmpty();
    }

    [Fact]
    public void Rank_must_reduce_squared_price_to_a_supported_unit()
    {
        var invalid = Replace(Fixture(), "strength", "PRICE * PRICE");
        DesignerReplay.Run(_service, invalid).Error.Should().Contain("Squared prices");
        var reduced = Replace(invalid, "strength", "PRICE * PRICE / PRIOR_CLOSE");
        DesignerReplay.Run(_service, reduced).Error.Should().BeNull();
    }

    [Theory]
    [InlineData("PRICE > PORTFOLIO_WEIGHT")]
    [InlineData("PRICE + MOMENTUM_63D > 1")]
    [InlineData("PRICE * HIGH_5D > 1")]
    [InlineData("PRICE / PRIOR_CLOSE > SMA_5D")]
    [InlineData("YIELD > 0")]
    public void Unsupported_units_and_sources_block_validation_and_replay(string source)
    {
        var request = Replace(Fixture(), "enter", source);
        _service.Validate(request.Document).IsValid.Should().BeFalse();
        DesignerReplay.Run(_service, request).Rows.Should().BeEmpty();
    }

    [Fact]
    public void Incomplete_or_ambiguous_inputs_never_publish_partial_results()
    {
        var request = Fixture();
        var doc = request.Document;
        var last = request.Sessions.Last();
        foreach (var invalid in new[]
        {
            request with { Document = doc with { Cells = doc.Cells.Where(c => c.CellId != "retain").ToArray() } },
            request with { Document = doc with { Cells = [.. doc.Cells, doc.Cells[0]] } },
            request with { Sessions = [.. request.Sessions, last] },
            request with { Sessions = [last with { Marks = new Dictionary<string, decimal> { ["BBB"] = 20 } }] }
        })
        {
            var result = DesignerReplay.Run(_service, invalid);
            result.Error.Should().NotBeNullOrEmpty();
            result.Rows.Should().BeEmpty();
        }
    }

    private static DesignerReplayRequest Replace(DesignerReplayRequest request, string id, string source) =>
        request with { Document = request.Document with
        {
            Cells = request.Document.Cells.Select(c => c.CellId == id ? c with { Source = source } : c).ToArray()
        } };
}
