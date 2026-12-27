using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Intercompany;
using Meridian.Storage.Ledger;
using Xunit;

namespace Meridian.Tests.FinancialOperations.Intercompany;

/// <summary>
/// Pins the one tenant-scope guard shared by the intercompany rate-fixing, obligation-horizon,
/// close-policy and accrual-schedule stores and the obligation-horizon service. Each previously
/// carried its own copy; the expectations below are the behaviour every copy had.
/// </summary>
public sealed class IntercompanyTenantScopeTests
{
    [Theory]
    [InlineData("tenant-a", "tenant-a")]
    [InlineData("  Tenant-A  ", "tenant-a")]
    [InlineData("TENANT-A", "tenant-a")]
    [InlineData("allocations", "allocations")]
    public void RequireSingle_NormalizesASingleTenantScope(string scope, string expected)
        => IntercompanyTenantScope.RequireSingle(scope).Should().Be(expected);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("all")]
    [InlineData(" ALL ")]
    [InlineData("All")]
    public void RequireSingle_RefusesBlankAndCrossTenantScopes(string scope)
    {
        var act = () => IntercompanyTenantScope.RequireSingle(scope);

        act.Should().Throw<UnauthorizedAccessException>().WithMessage("A single tenant scope is required.");
    }

    [Fact]
    public void RequireSingle_RefusesNull()
    {
        var act = () => IntercompanyTenantScope.RequireSingle(null!);

        act.Should().Throw<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task ObligationHorizonService_RefusesTheCrossTenantScopeBeforeReadingTheStore()
    {
        var store = new CountingHorizonStore();
        var service = new IntercompanyObligationHorizonService(store);

        var act = () => service.GetAsync("all");

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        store.ListCalls.Should().Be(0);
    }

    [Fact]
    public async Task ObligationHorizonService_ReadsTheStoreUnderTheNormalizedTenantKey()
    {
        var store = new CountingHorizonStore();
        var service = new IntercompanyObligationHorizonService(store);

        await service.GetAsync("  Tenant-A ");

        store.LastTenant.Should().Be("tenant-a");
    }

    private sealed class CountingHorizonStore : IIntercompanyObligationHorizonStore
    {
        public int ListCalls { get; private set; }

        public string? LastTenant { get; private set; }

        public Task<IReadOnlyList<IntercompanyObligationHorizonSettingDto>> ListAsync(string tenantId, CancellationToken ct = default)
        {
            ListCalls++;
            LastTenant = tenantId;
            return Task.FromResult<IReadOnlyList<IntercompanyObligationHorizonSettingDto>>([]);
        }

        public Task<IntercompanyObligationHorizonSettingDto?> GetAsync(string tenantId, Guid settingId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IntercompanyObligationHorizonSettingDto> AppendAsync(IntercompanyObligationHorizonSettingDto next, long expectedVersion, CancellationToken ct = default)
            => throw new NotSupportedException();
    }
}
