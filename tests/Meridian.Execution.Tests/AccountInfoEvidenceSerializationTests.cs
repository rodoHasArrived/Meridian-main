using System.Text.Json;
using FluentAssertions;
using Meridian.Execution.Sdk;
using Xunit;

namespace Meridian.Execution.Tests;

public sealed class AccountInfoEvidenceSerializationTests
{
    [Fact]
    public void LegacyAccountInfo_AbsentCashEvidence_RemainsUnknownAndDoesNotChangeSerializedShape()
    {
        const string json = """{"AccountId":"synthetic-account","Cash":0,"Currency":"USD"}""";
        var legacy = JsonSerializer.Deserialize<AccountInfo>(json)!;

        legacy.Cash.Should().Be(0m);
        legacy.CashEvidenceComplete.Should().BeNull("legacy zero cannot establish reported cash evidence");
        using var serialized = JsonDocument.Parse(JsonSerializer.Serialize(legacy));
        serialized.RootElement.TryGetProperty("CashEvidenceComplete", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AccountInfo_CashEvidence_RoundTripsWithoutChangingTheCashValue(bool evidenceComplete)
    {
        var observation = new AccountInfo
        {
            AccountId = "synthetic-account",
            Cash = 0m,
            Currency = "USD",
            CashEvidenceComplete = evidenceComplete,
            RetrievedAt = new DateTimeOffset(2026, 3, 2, 15, 30, 0, TimeSpan.Zero)
        };

        var retained = JsonSerializer.Deserialize<AccountInfo>(JsonSerializer.Serialize(observation))!;
        retained.Should().Be(observation);
        retained.CashEvidenceComplete.Should().Be(evidenceComplete);
    }
}
