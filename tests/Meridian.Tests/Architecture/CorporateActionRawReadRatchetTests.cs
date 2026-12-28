using System.Text.RegularExpressions;
using FluentAssertions;
using Meridian.Tests.TestHelpers;

namespace Meridian.Tests.Architecture;

/// <summary>
/// The effective read (<c>GetEffectiveCorporateActionsAsync</c>) is the default. A raw read returns an
/// amended or cancelled action beside the row that replaced it, so counting raw rows counts a dividend
/// twice. <c>GetCorporateActionsIncludingMergedAsync</c> returns raw rows too. Every raw caller is listed here with the reason it needs the rows; a new one fails until it is
/// switched or listed.
/// </summary>
[Trait("Category", "Architecture")]
public sealed class CorporateActionRawReadRatchetTests
{
    private static readonly Regex RawRead = new(@"\.GetCorporateActions(IncludingMerged)?Async\s*\(", RegexOptions.CultureInvariant);

    // Repository-relative path → raw calls. Each folds the amendment chain itself or lists history.
    private static readonly IReadOnlyDictionary<string, int> RawReadSites = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        // The default read itself, and the read that adds a merged duplicate's rows (its own and the duplicate's).
        ["src/Meridian.Contracts/SecurityMaster/ISecurityCorporateActionsQueryService.cs"] = 3,
        // Replays need the rows known at each simulated instant, and fold them there.
        ["src/Meridian.Backtesting/StrategyBuilder/StrategyBuilderReferenceService.cs"] = 1,
        ["src/Meridian.Backtesting/CorporateActionAdjustmentService.cs"] = 2,
        ["src/Meridian.Backtesting/Engine/CanonicalBacktestActions.cs"] = 1,
        ["src/Meridian.Backtesting/SecurityMasterBacktestAssetEventSource.cs"] = 1,
        ["src/Meridian.QuantScript/Api/QuantDataContext.cs"] = 1,
        // These project the effective state and also need the superseded or cancelled rows.
        ["src/Meridian.Execution/Services/PaperStockSplitService.cs"] = 1,
        ["src/Meridian.Application/SecurityMaster/SecurityMasterCostBasisAdjustmentService.cs"] = 1,
        ["src/Meridian.Application/SecurityMaster/CorporateActions/CorporateActionLotPlanProposer.cs"] = 1,
        // Journals can name any version in the chain, including the replaced ones.
        ["src/Meridian.Application/SecurityMaster/CorporateActions/CorporateActionImpactPreviewService.cs"] = 1,
        ["src/Meridian.Application/SecurityMaster/CorporateActions/CorporateActionCashDividendEligibilityResolver.cs"] = 1,
        ["src/Meridian.Ui.Shared/Services/AutomatedJournalEventProducers.cs"] = 1,
        ["src/Meridian.Ui.Shared/Services/DividendSettlementEventProducer.cs"] = 1,
        ["src/Meridian.Ui.Shared/Services/SecurityFactorHistoryReader.cs"] = 1,
        // History listings, plus the income cash-flow endpoint, which folds the rows.
        ["src/Meridian.Ui.Shared/Endpoints/SecurityMasterEndpoints.cs"] = 2,
        ["src/Meridian.Ui.Shared/Services/SecurityMasterWorkbenchQueryService.cs"] = 1,
        ["src/Meridian.Wpf/ViewModels/SecurityMasterViewModel.cs"] = 1,
    };

    [Fact]
    public void EveryRawRead_IsClassified()
    {
        var root = FindRepositoryRoot();
        var counts = RepositoryFileWalker.EnumerateFiles(Path.Combine(root, "src"), "*.cs")
            .Select(file => (Path: Path.GetRelativePath(root, file).Replace('\\', '/'), File: file))
            .Where(static item => !item.Path.Contains("/bin/", StringComparison.Ordinal) && !item.Path.Contains("/obj/", StringComparison.Ordinal))
            .Select(static item => (item.Path, Count: RawRead.Matches(File.ReadAllText(item.File)).Count))
            .Where(static item => item.Count > 0)
            .ToDictionary(static item => item.Path, static item => item.Count, StringComparer.Ordinal);

        counts.Should().BeEquivalentTo(RawReadSites,
            "money, quantities and schedules read GetEffectiveCorporateActionsAsync; a caller that needs the raw rows is listed with its reason");
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Meridian.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Unable to locate the repository root.");
    }
}
