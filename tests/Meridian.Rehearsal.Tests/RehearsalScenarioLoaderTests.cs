using FluentAssertions;
using Meridian.Rehearsal.Tests.Scenarios;

namespace Meridian.Rehearsal.Tests;

public sealed class RehearsalScenarioLoaderTests
{
    private const string Valid = """
        {
          "id": "sample",
          "title": "Sample",
          "evidenceLabel": "synthetic-verified",
          "clock": { "start": "2026-01-31T22:00:00Z" },
          "period": { "from": "2026-01-01", "to": "2026-01-31" },
          "actors": { "maker": ["ManageLedgerReports"] },
          "steps": [
            { "id": "read", "kind": "http", "actor": "maker",
              "request": { "method": "GET", "route": "/api/ledger/thing" },
              "checkpoints": ["amount"] }
          ],
          "checkpoints": [
            { "id": "amount", "covers": [ { "item": "W9-REHEARSAL-012", "criteria": [1] } ],
              "assert": [ { "path": "$.total", "equals": "1.10" } ] }
          ]
        }
        """;

    [Fact]
    public void AValidScenarioLoadsAndKeepsItsSourceText()
    {
        var scenario = RehearsalScenarioLoader.Parse(Valid, "/tmp/sample.json");

        scenario.Id.Should().Be("sample");
        scenario.SourceText.Should().Be(Valid);
        scenario.Steps.Single().Request!.Route.Should().Be("/api/ledger/thing");
        scenario.Checkpoints.Single().Assert.Single().EqualTo.Should().Be("1.10");
    }

    [Theory]
    [InlineData("\"id\": \"sample\"", "\"id\": \"other\"", "does not match the file name")]
    [InlineData("\"synthetic-verified\"", "\"live-verified\"", "synthetic evidence only")]
    [InlineData("\"kind\": \"http\"", "\"kind\": \"shell\"", "unknown kind")]
    [InlineData("\"actor\": \"maker\"", "\"actor\": \"nobody\"", "does not declare")]
    [InlineData("\"equals\": \"1.10\"", "\"equals\": 1.10", "not valid")]
    [InlineData("\"equals\": \"1.10\"", "\"equals\": \"1.10\", \"exists\": true", "exactly one")]
    [InlineData("\"checkpoints\": [\"amount\"]", "\"checkpoints\": [\"missing\"]", "unknown checkpoint")]
    [InlineData("\"checkpoints\": [\"amount\"] }", "\"checkpoints\": [] }", "never evaluated")]
    [InlineData("\"route\": \"/api/ledger/thing\"", "\"route\": \"https://example.test/x\"", "must start with '/api/'")]
    [InlineData("\"criteria\": [1]", "\"criteria\": [0]", "criterion index below 1")]
    [InlineData("\"title\": \"Sample\",", "\"title\": \"Sample\", \"surprise\": true,", "not valid")]
    [InlineData("\"route\": \"/api/ledger/thing\" }", "\"route\": \"/api/ledger/thing\", \"bodyFile\": \"../escape.json\" }", "leaves the scenario directory")]
    public void AMalformedScenarioIsRejectedWithTheFileName(string find, string replace, string expectedReason)
    {
        Valid.Should().Contain(find);
        var act = () => RehearsalScenarioLoader.Parse(Valid.Replace(find, replace, StringComparison.Ordinal), "/tmp/sample.json");

        act.Should().Throw<InvalidOperationException>().Where(e => e.Message.Contains("/tmp/sample.json") && e.Message.Contains(expectedReason));
    }

    [Fact]
    public void AClockStepCannotMoveBackwards()
    {
        var json = Valid.Replace("\"steps\": [", "\"steps\": [ { \"id\": \"rewind\", \"kind\": \"advance-clock\", \"to\": \"2026-01-01T00:00:00Z\" },", StringComparison.Ordinal);

        var act = () => RehearsalScenarioLoader.Parse(json, "/tmp/sample.json");

        act.Should().Throw<InvalidOperationException>().WithMessage("*moves the clock backwards*");
    }

    [Fact]
    public void AServiceStepNeedsAnOperationAndCarriesNoRequest()
    {
        const string steps = "\"steps\": [";
        var valid = Valid.Replace(steps, steps + " { \"id\": \"bind\", \"kind\": \"service\", \"operation\": \"tenancy.bindFundProfile\", \"arguments\": { \"fundProfileId\": \"p\" } },", StringComparison.Ordinal);
        RehearsalScenarioLoader.Parse(valid, "/tmp/sample.json").Steps[0].Operation.Should().Be("tenancy.bindFundProfile");

        var noOperation = () => RehearsalScenarioLoader.Parse(valid.Replace("\"operation\": \"tenancy.bindFundProfile\", ", string.Empty, StringComparison.Ordinal), "/tmp/sample.json");
        noOperation.Should().Throw<InvalidOperationException>().WithMessage("*needs an operation*");

        var withRequest = () => RehearsalScenarioLoader.Parse(valid.Replace("\"kind\": \"service\",", "\"kind\": \"service\", \"request\": { \"method\": \"GET\", \"route\": \"/api/x\" },", StringComparison.Ordinal), "/tmp/sample.json");
        withRequest.Should().Throw<InvalidOperationException>().WithMessage("*cannot carry a request*");
    }

    [Fact]
    public void LoadDirectoryReadsEveryJsonFile()
    {
        var directory = Directory.CreateTempSubdirectory("rehearsal-loader").FullName;
        try
        {
            File.WriteAllText(Path.Combine(directory, "sample.json"), Valid);
            RehearsalScenarioLoader.LoadDirectory(directory).Should().ContainSingle();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void EveryCommittedScenarioLoads()
    {
        RehearsalScenarioLoader.LoadAll().Should().NotBeEmpty();
    }
}
