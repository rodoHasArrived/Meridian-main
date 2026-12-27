using FluentAssertions;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// Pins the one lookup every strategy-run service uses to read a run by id inside a tenant and
/// company scope (<see cref="StrategyRunRepositoryVisibility.GetVisibleRunAsync"/>). The expected
/// answers are written out per case; none is derived from the visibility rule itself.
/// </summary>
public sealed class StrategyRunVisibleLookupTests
{
    private static readonly DateTimeOffset StartedAt = new(2026, 12, 22, 14, 0, 0, TimeSpan.Zero);

    [Theory]
    // A run retained for tenant-a / company-a.
    [InlineData("scoped", "tenant-a", "company-a", true)]
    [InlineData("scoped", " tenant-a ", " company-a ", true)]
    [InlineData("scoped", "tenant-a", "company-b", false)]
    [InlineData("scoped", "tenant-b", "company-a", false)]
    [InlineData("scoped", "TENANT-A", "company-a", false)]
    // A scope with a missing identifier never matches a retained scoped run.
    [InlineData("scoped", "tenant-a", null, false)]
    [InlineData("scoped", null, "company-a", false)]
    [InlineData("scoped", null, null, false)]
    [InlineData("scoped", "tenant-a", " ", false)]
    // A run that declared neither identifier is legacy and stays readable by every scope.
    [InlineData("legacy", "tenant-a", "company-a", true)]
    [InlineData("legacy", "tenant-b", "company-b", true)]
    [InlineData("legacy", null, null, true)]
    // A run that declared only one identifier, or a blank one, is not legacy and matches no scope.
    [InlineData("partial", "tenant-a", "company-a", false)]
    [InlineData("partial", "tenant-a", null, false)]
    [InlineData("blank-company", "tenant-a", "company-a", false)]
    [InlineData("blank-company", "tenant-a", " ", false)]
    // The covered-call strategy is never legacy, even with no identifiers.
    [InlineData("covered-call-unscoped", "tenant-a", "company-a", false)]
    [InlineData("covered-call-unscoped", null, null, false)]
    [InlineData("covered-call-scoped", "tenant-a", "company-a", true)]
    [InlineData("covered-call-scoped", "tenant-b", "company-b", false)]
    // An id nobody recorded.
    [InlineData("missing", "tenant-a", "company-a", false)]
    public async Task AScopedCaller_SeesOnlyItsOwnRunsAndLegacyRuns(
        string runId, string? tenantId, string? companyId, bool expectedVisible)
    {
        IStrategyRepository repository = await SeedAsync();

        var run = await repository.GetVisibleRunAsync(
            runId, new StrategyRunReadScope(tenantId, companyId), CancellationToken.None);

        (run is not null).Should().Be(expectedVisible);
        if (expectedVisible)
        {
            run!.RunId.Should().Be(runId);
        }
    }

    [Theory]
    [InlineData("legacy", true)]
    [InlineData("scoped", false)]
    [InlineData("partial", false)]
    [InlineData("blank-company", false)]
    [InlineData("covered-call-unscoped", false)]
    [InlineData("covered-call-scoped", false)]
    [InlineData("missing", false)]
    public async Task AnUnscopedCaller_SeesLegacyRunsOnly(string runId, bool expectedVisible)
    {
        IStrategyRepository repository = await SeedAsync();

        var run = await repository.GetVisibleRunAsync(runId, scope: null, CancellationToken.None);

        (run is not null).Should().Be(expectedVisible);
    }

    [Fact]
    public async Task AForeignRun_IsIndistinguishableFromAMissingOne()
    {
        // The lookup must not tell a caller that an id exists in another tenant.
        IStrategyRepository repository = await SeedAsync();
        var foreign = new StrategyRunReadScope("tenant-b", "company-b");

        var hidden = await repository.GetVisibleRunAsync("scoped", foreign, CancellationToken.None);
        var absent = await repository.GetVisibleRunAsync("missing", foreign, CancellationToken.None);

        hidden.Should().BeNull();
        absent.Should().BeNull();
        (await repository.GetRunByIdAsync("scoped", CancellationToken.None)).Should().NotBeNull(
            "the run exists; only the scope hides it");
    }

    [Fact]
    public void TheScopeHasValueEquality_SoRepositoriesAndServicesShareOneInstance()
    {
        // Services used to copy a read scope into a second record before calling the repository.
        // One record with value equality means the scope a caller builds is the scope the
        // repository receives, untrimmed; the visibility rule trims when it compares.
        var scope = new StrategyRunReadScope(" tenant-a ", " company-a ");

        scope.Should().Be(new StrategyRunReadScope(" tenant-a ", " company-a "));
        scope.Should().NotBe(new StrategyRunReadScope("tenant-a", "company-a"));
        StrategyRunRepositoryVisibility.TryCreateScopeKey(scope, out var key).Should().BeTrue();
        key.TenantId.Should().Be("tenant-a");
        key.CompanyId.Should().Be("company-a");
    }

    private static async Task<StrategyRunStore> SeedAsync()
    {
        var store = new StrategyRunStore();
        await store.RecordRunAsync(Run("scoped", "momentum", Scope("tenant-a", "company-a")));
        await store.RecordRunAsync(Run("legacy", "momentum", parameters: null));
        await store.RecordRunAsync(Run("partial", "momentum",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["workstationTenantId"] = "tenant-a" }));
        await store.RecordRunAsync(Run("blank-company", "momentum", Scope("tenant-a", " ")));
        await store.RecordRunAsync(Run("covered-call-unscoped", "covered-call-overwrite", parameters: null));
        await store.RecordRunAsync(Run("covered-call-scoped", "covered-call-overwrite:desk",
            Scope("tenant-a", "company-a")));
        return store;
    }

    private static Dictionary<string, string> Scope(string tenantId, string companyId) =>
        new(StringComparer.Ordinal)
        {
            ["workstationTenantId"] = tenantId,
            ["workstationCompanyId"] = companyId
        };

    private static StrategyRunEntry Run(
        string runId, string strategyId, IReadOnlyDictionary<string, string>? parameters) =>
        new(runId, strategyId, strategyId, RunType.Backtest, StartedAt, EndedAt: null, Metrics: null,
            ParameterSet: parameters);
}
