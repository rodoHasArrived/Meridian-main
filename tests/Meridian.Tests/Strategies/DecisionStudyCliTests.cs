using System.Text.Json;
using System.Text.Json.Nodes;
using Meridian.Tests.Infrastructure;

namespace Meridian.Tests.Strategies;

public sealed class DecisionStudyCliTests : TempDirectoryTestBase
{
    private readonly JsonObject _study = JsonSerializer.SerializeToNode(DecisionStudyExample.Create())!.AsObject();

    [Fact]
    public async Task RunsOneStudyWithNoPlaceholdersAndProducesStableJson()
    {
        foreach (var name in new[] { "Amendment", "Withdrawal", "Dependency", "Questions" })
            _study.Remove(name);

        var json = _study.ToJsonString();
        var first = await RunAsync(json);
        var second = await RunAsync(json);
        Assert.Equal(0, first.ExitCode);
        Assert.Empty(first.Error);
        Assert.Equal(first, second);
        var result = JsonNode.Parse(first.Output)!.AsObject();
        Assert.True(result["AdvisoryOnly"]!.GetValue<bool>());
        Assert.Equal("fixture-v1", result["Scope"]!["EvidenceVersion"]!.GetValue<string>());
        Assert.Equal(-1000m, result["Short"]!["RemainingNet"]!.GetValue<decimal>());
        Assert.False(result.ContainsKey("Withdrawal"));
    }

    [Fact]
    public async Task RejectsMissingAndDuplicateAmountsInsteadOfUsingDefaults()
    {
        var json = _study.ToJsonString();
        await AssertRejectedAsync(json.Replace("\"Shares\":1000", "\"Shares\":10,\"Shares\":1000"));
        _study["Short"]!.AsObject().Remove("DividendPerShare");
        await AssertRejectedAsync(_study.ToJsonString());
    }

    [Fact]
    public async Task RejectsUnknownFieldsAndNullRows()
    {
        _study["Questions"]![0] = null;
        await AssertRejectedAsync(_study.ToJsonString());
        _study.Remove("Questions");
        _study["Execute"] = true;
        await AssertRejectedAsync(_study.ToJsonString());
    }

    [Fact]
    public async Task RequiresExplicitTimeZoneForReplay()
    {
        _study["Scope"]!["AsOf"] = "2026-01-01T00:00:00";
        await AssertRejectedAsync(_study.ToJsonString());
        _study["Scope"]!["AsOf"] = "2026-01-01T00:00:00Z";
        Assert.Equal(0, (await RunAsync(_study.ToJsonString())).ExitCode);
    }

    [Fact]
    public async Task MissingFileAndExtraArgumentsAreDistinctErrors()
    {
        var path = Path.Combine(TestDataRoot, "absent.json");
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(7, await DecisionStudyCli.RunAsync(["--decision-study", path], output, error));
        Assert.Equal(2, await DecisionStudyCli.RunAsync(["--decision-study", path, "--demo"], output, error));
        Assert.Empty(output.ToString());
    }

    private async Task AssertRejectedAsync(string json)
    {
        var result = await RunAsync(json);
        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.Contains("Study rejected", result.Error);
    }

    private async Task<(int ExitCode, string Output, string Error)> RunAsync(string json)
    {
        var path = Path.Combine(TestDataRoot, "input.json");
        await File.WriteAllTextAsync(path, json);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = await DecisionStudyCli.RunAsync(["--decision-study", path], output, error);
        Assert.Equal(json, await File.ReadAllTextAsync(path));
        return (exitCode, output.ToString(), error.ToString());
    }
}
