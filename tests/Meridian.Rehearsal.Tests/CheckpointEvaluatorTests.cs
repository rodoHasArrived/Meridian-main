using System.Text.Json;
using FluentAssertions;
using Meridian.Rehearsal.Tests.Runner;
using Meridian.Rehearsal.Tests.Scenarios;

namespace Meridian.Rehearsal.Tests;

public sealed class CheckpointEvaluatorTests
{
    private static readonly JsonElement Response = JsonDocument.Parse("""
        {
          "total": "1.10",
          "units": 3,
          "posted": true,
          "nothing": null,
          "lines": [
            { "account": "1300", "debit": "100.00", "source": { "kind": "loan" } },
            { "account": "4100", "credit": "100.00" }
          ]
        }
        """).RootElement;

    private static RehearsalCheckpointResult Evaluate(params RehearsalAssertion[] assertions)
        => CheckpointEvaluator.Evaluate(new("cp", [new("W9-REHEARSAL-012", [1])], assertions), "step", Response, static t => t.Replace("{{acct}}", "1300", StringComparison.Ordinal));

    [Fact]
    public void DecimalStringsCompareExactly()
    {
        Evaluate(new RehearsalAssertion("$.total", EqualTo: "1.10")).Outcome.Should().Be(RehearsalOutcome.Passed);

        var loose = Evaluate(new RehearsalAssertion("$.total", EqualTo: "1.1"));
        loose.Outcome.Should().Be(RehearsalOutcome.Failed);
        loose.Assertions.Single().Actual.Should().Be("1.10");
    }

    [Fact]
    public void NumbersAndBooleansCompareByTheirRawToken()
    {
        Evaluate(new RehearsalAssertion("$.units", EqualTo: "3"), new RehearsalAssertion("$.posted", EqualTo: "true"))
            .Outcome.Should().Be(RehearsalOutcome.Passed);
    }

    [Fact]
    public void IndexFilterCountExistsAndAbsentAllWork()
    {
        Evaluate(
            new RehearsalAssertion("$.lines[1].credit", EqualTo: "100.00"),
            new RehearsalAssertion("$.lines[?account=='1300'].debit", EqualTo: "100.00"),
            new RehearsalAssertion("$.lines[?source.kind=='loan'].account", EqualTo: "1300"),
            new RehearsalAssertion("$.lines", Count: 2),
            new RehearsalAssertion("$.total", Exists: true),
            new RehearsalAssertion("$.nothing", Absent: true),
            new RehearsalAssertion("$.lines[?account=='9999']", Absent: true),
            new RehearsalAssertion("$.missing.deeper", Absent: true))
            .Outcome.Should().Be(RehearsalOutcome.Passed);
    }

    [Fact]
    public void AMissingValueFailsEqualsCountAndExists()
    {
        var result = Evaluate(
            new RehearsalAssertion("$.missing", EqualTo: "x"),
            new RehearsalAssertion("$.total", Count: 1),
            new RehearsalAssertion("$.nothing", Exists: true));

        result.Outcome.Should().Be(RehearsalOutcome.Failed);
        result.Assertions.Should().OnlyContain(a => !a.Passed);
        result.Failures.Should().HaveCount(3);
    }

    [Fact]
    public void ATemplatedExpectationRecordsAMarkerInsteadOfTheRunSpecificValue()
    {
        var result = Evaluate(new RehearsalAssertion("$.lines[0].account", EqualTo: "{{acct}}"));

        result.Outcome.Should().Be(RehearsalOutcome.Passed);
        result.Assertions.Single().Actual.Should().Be(CheckpointEvaluator.MatchesCapture);
    }

    [Theory]
    [InlineData("total")]
    [InlineData("$.lines[x]")]
    [InlineData("$.lines[?account=1300]")]
    [InlineData("$.lines[0")]
    public void AMalformedPathThrows(string path)
    {
        var act = () => JsonPath.TrySelect(Response, path, out _);

        act.Should().Throw<FormatException>();
    }
}
