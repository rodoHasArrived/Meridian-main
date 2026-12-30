using System.Text.Json;
using Meridian.Tools.FinancialConnectionCheck;
using Xunit.Abstractions;

namespace Meridian.Tests.Integration;

/// <summary>One explicitly selected, authorized provider read. See docs/operators/verify-financial-connections.md.</summary>
[Collection("Sequential")]
[Trait("Category", "Integration")]
[Trait("Category", "LiveProvider")]
public sealed class FinancialConnectionLiveTests(ITestOutputHelper output)
{
    [FinancialConnectionLiveFact]
    public async Task SelectedAccount_ReportsReadOnlyEvidence()
    {
        Assert.True(FinancialConnectionLiveFactAttribute.Enabled);
        var target = Environment.GetEnvironmentVariable("MERIDIAN_VERIFY_TARGET") ?? string.Empty;
        var receipt = await ConnectionCheck.RunAsync(["--read-only", target], Environment.GetEnvironmentVariable,
            CancellationToken.None);
        output.WriteLine(JsonSerializer.Serialize(receipt, JsonSerializerOptions.Web));
        Assert.Equal("read-verified", receipt.Status);
        Assert.Equal(0, receipt.ExitCode);
    }
}

public sealed class FinancialConnectionLiveFactAttribute : FactAttribute
{
    internal static bool Enabled => Environment.GetEnvironmentVariable("MERIDIAN_RUN_FINANCIAL_READ_CHECK") == "1";

    public FinancialConnectionLiveFactAttribute()
    {
        if (!Enabled)
            Skip = "Live financial reads require MERIDIAN_RUN_FINANCIAL_READ_CHECK=1 and one explicit target.";
    }
}
