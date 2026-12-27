using FluentAssertions;
using Meridian.Tests.TestHelpers;

namespace Meridian.Tests.Architecture;

/// <summary>
/// Ratchet for rules that were once written in several files and now have one owner. Each entry
/// names a spelling the removed copies used and the only source file that may still contain it.
/// <para>
/// The scan is a tripwire, not a proof: it finds the spellings the removed copies used, not every
/// way the rule could be rewritten. See <c>docs/engineering/dead-code-inventory.md</c>
/// (2026-12-21 second pass, 2026-12-22 pass, 2026-12-23 pass) for what each owner replaced.
/// </para>
/// </summary>
[Trait("Category", "Architecture")]
public sealed class SharedRuleOwnershipRatchetTests
{
    private static readonly string[] SkippedPathSegments = ["/bin/", "/obj/", "/node_modules/"];

    public static TheoryData<string, string> OwnedSpellings => new()
    {
        // The stable code of an accounting migration run kind (retained in issue codes and evidence).
        { "AccountingMigrationRunKindDto.DimensionalBackfill => \"dimensional-backfill\"", "src/Meridian.Ui.Shared/Services/AccountingMigrationRolloutRules.cs" },
        // The canonical production dimensions a certified dimensional backfill must retain.
        { "MissingCanonicalProductionDimensions(LedgerDimensionSetDto", "src/Meridian.Ui.Shared/Services/AccountingMigrationRolloutRules.cs" },
        // The bound on recent provider-integration runs.
        { "const int MaxRecentRunLimit", "src/Meridian.Application/Integrations/ProviderIntegrationRecentRunLimit.cs" },
        { "int NormalizeLimit(int recentRunLimit)", "src/Meridian.Application/Integrations/ProviderIntegrationRecentRunLimit.cs" },
        // The worksheet-name rule of the Meridian.Documents workbooks.
        { "string UniqueSheetName(", "src/Meridian.Documents/ExcelSheetNames.cs" },
        // The fund-event subject id parser.
        { "string? TryResolveFundProfileIdFromFundEventId(", "src/Meridian.Ui.Shared/Evidence/EvidenceContributors.cs" },
        // The scoped read of one strategy run by id.
        { "Task<StrategyRunEntry?> GetVisibleRunAsync(", "src/Meridian.Strategies/Interfaces/IStrategyRepository.cs" },
        // The tenant and company scope of a strategy run has one record, StrategyRunReadScope.
        { "record StrategyRunRepositoryScope(", "src/Meridian.Strategies/Services/StrategyRunReadScope.cs" },
        // Ordered quantity not yet filled, floored at zero.
        { "Math.Max(0m, order.Quantity - order.FilledQuantity)", "src/Meridian.Execution.Sdk/OrderQuantities.cs" },
        // The walk from an escalation release back to the authority the order was parked with.
        { "current.Origin == OrderCommandOrigin.EscalationRelease && current.ReleasedFrom is { } parked", "src/Meridian.Execution/OrderManagement/OrderAuthority.cs" },
        // How a cancellation reaches a gateway with, or without, explicit identifier namespaces.
        { "is IExplicitOrderCancellationGateway explicitCancellationGateway", "src/Meridian.Execution/OrderManagement/ExecutionGatewayCancellation.cs" },
        // The untimed mutation lease of the file-backed reconciliation stores.
        { "async Task<FileStream> AcquireMutationLeaseAsync(CancellationToken ct)", "src/Meridian.Strategies/Services/ReconciliationMutationLease.cs" },
        // Opening an append-only strategy history: only a missing file or directory is empty.
        { "FileStream? OpenHistory()", "src/Meridian.Strategies/Storage/JsonlHistoryFile.cs" },
        // Which ledger accounts are cash, by the naming convention and as the posting chart spells them.
        { "StartsWith(\"Cash\", StringComparison.OrdinalIgnoreCase)", "src/Meridian.Ledger/LedgerCashAccounts.cs" },
        { "Name.EndsWith(\")\", StringComparison.Ordinal)", "src/Meridian.Ledger/LedgerCashAccounts.cs" },
        { "account.Name.EndsWith(')')", "src/Meridian.Ledger/LedgerCashAccounts.cs" },
        // Book net assets of a set of financial statements.
        { "before.TotalAssets - before.TotalLiabilities", "src/Meridian.Ledger/LedgerFinancialStatements.cs" },
        { "statements.TotalAssets - statements.TotalLiabilities", "src/Meridian.Ledger/LedgerFinancialStatements.cs" },
        // Whether an account is inside a statement's financial-account scope.
        { "Account.FinancialAccountId, financialAccountId.Trim()", "src/Meridian.Ledger/LedgerDimensionScope.cs" },
        { "bool MatchesFinancialAccount(LedgerAccount account", "src/Meridian.Ledger/LedgerDimensionScope.cs" },
        // The time zone of the US equity session.
        { "TimeZoneInfo ResolveExchangeZone()", "src/Meridian.Execution/Events/ExchangeTradeDate.cs" },
        // The "--key value" command-line reader.
        { "string? GetArgValue(string[] args", "src/Meridian.Platform/Runtime/CliModeResolver.cs" },
        // Types that once had a same-named second declaration in Ui.Shared or Workstation.Abstractions.
        { "class BackfillCoordinator : ", "src/Meridian.Application/Backfill/BackfillCoordinator.cs" },
        { "class ImmutableAuditLogService", "src/Meridian.Audit/Compliance/ComplianceServices.cs" },
        { "record OperationsContinuityWorkflowDto(", "src/Meridian.Contracts/Workstation/OperationsContinuityDtos.cs" },
    };

    [Theory]
    [MemberData(nameof(OwnedSpellings))]
    public void ASharedRule_IsSpelledOnlyByItsOwner(string spelling, string owner)
    {
        var root = FindRepositoryRoot();
        var sites = new List<string>();
        foreach (var file in RepositoryFileWalker.EnumerateFiles(Path.Combine(root, "src"), "*.cs"))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (SkippedPathSegments.Any(segment => ("/" + relative).Contains(segment, StringComparison.Ordinal)))
            {
                continue;
            }

            if (File.ReadAllText(file).Contains(spelling, StringComparison.Ordinal))
            {
                sites.Add(relative);
            }
        }

        File.Exists(Path.Combine(root, owner)).Should().BeTrue(
            "the owner '{0}' moved; update this ratchet to its new path", owner);
        sites.Where(site => !string.Equals(site, owner, StringComparison.Ordinal)).Should().BeEmpty(
            "'{0}' has one owner ({1}); call it instead of writing the rule again", spelling, owner);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Meridian.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Unable to locate Meridian repository root from test output directory.");
    }
}
