using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Plaid;
using static Meridian.Tests.Contracts.FinancialSyncFixtures;

namespace Meridian.Tests.Contracts;

public sealed class FinancialSyncContractsTests
{
    [Fact]
    public void Scope_RoundTripsAndSeparatesOpaqueIdentities()
    {
        var clone = JsonSerializer.Deserialize<FinancialSyncScope>(JsonSerializer.Serialize(Scope))!;
        clone.SourceKey("bank", "t1").Should().Be(Scope.SourceKey("bank", "t1"));
        var alternatives = new[] { Scope with { TenantId = "other" }, Scope with { CompanyId = "other" },
            Scope with { ConnectionId = "other" }, Scope with { Environment = "production" } };
        alternatives.Select(s => s.SourceKey("bank", "t1")).Append(Scope.SourceKey("BANK", "t1"))
            .Append(Scope.SourceKey("bank", "t1")).Append(Scope.SourceKey("bank", "t2")).Should().OnlyHaveUniqueItems();
        var invalid = () => (Scope with { TenantId = "all" }).Key;
        invalid.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void PublicEvidence_OmitsCursorAndPreservesUnknowns()
    {
        var checkpoint = new FinancialSyncCheckpoint(2, "private-cursor");
        JsonSerializer.Serialize(checkpoint).Should().NotContain("private-cursor");
        checkpoint.ToString().Should().NotContain("private-cursor");
        var old = JsonSerializer.Deserialize<PlaidSyncRequest>("""{"ItemId":"item"}""")!;
        old.CommandId.Should().BeNull();
        var control = new FinancialControlTotal(Guid.NewGuid(), "USD", null, null, null, 0, 0, 0, null, null, FinancialVerification.Unavailable);
        JsonSerializer.Deserialize<FinancialControlTotal>(JsonSerializer.Serialize(control)).Should().Be(control);
        JsonSerializer.Deserialize<PlaidTransactionsSyncResult[]>(JsonSerializer.Serialize(R2))!.Should().BeEquivalentTo(R2);
    }

    [Fact]
    public void StateAndCounts_RejectInvalidShortcuts()
    {
        FinancialSyncLifecycle.Allows(FinancialSyncStatus.Fetching, FinancialSyncStatus.Completed).Should().BeFalse();
        FinancialSyncLifecycle.Allows(FinancialSyncStatus.Publishing, FinancialSyncStatus.Completed).Should().BeTrue();
        FinancialSyncLifecycle.Allows(FinancialSyncStatus.Completed, FinancialSyncStatus.Fetching).Should().BeFalse();
        new FinancialImportCounts(3, 1, 1, 1).Balanced.Should().BeTrue();
        new FinancialImportCounts(3, 1, 1).Balanced.Should().BeFalse();
    }
}
