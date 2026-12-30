using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.PrivateCapital;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.PrivateCapital;
using Meridian.Ui.Shared.Contracts;

namespace Meridian.Ui.Shared.Services;

/// <summary>Reads the retained valuations of the supplied, already authorized private assets.</summary>
public delegate Task<IReadOnlyDictionary<Guid, PrivateAssetValuationStanding>> PrivateAssetValuationReader(
    IReadOnlyCollection<Guid> privateAssetIds, CancellationToken ct);

/// <summary>The structure record that owns a private asset, with the access scope that protects it.</summary>
public sealed record PrivateAssetOwner(Guid OwnerId, string DisplayName, AccessScopeKindDto ScopeKind);

public sealed record PrivateAssetIdentity(Guid PrivateAssetId, string DisplayName, PrivateAssetOwner Owner);

/// <summary>Which private assets one household has, before any valuation is read.</summary>
public sealed record HouseholdPrivateAssets(
    Guid FamilyOfficeId, string BaseCurrency, IReadOnlyList<PrivateAssetIdentity> Assets, IReadOnlyList<PrivateAssetOwner> PossibleOwners);

public sealed partial class FamilyOfficeReadService
{
    /// <summary>The fund-structure assignment that says an owner holds a private asset.</summary>
    public const string PrivateAssetAssignmentType = "PrivateAssetMark";

    // A private asset has no statement to compare with. A current value whose document still verifies is as far
    // as it can be checked, and it is named as that rather than as reconciled.
    private const string DocumentedStatus = "Documented";

    private static bool IsReconciledOrDocumented(PrivateAssetSummaryDto asset)
        => asset.ReconciliationStatus is DocumentedStatus or "Reconciled";

    /// <summary>The household's private assets and who could own a new one; null when the household is not in the caller's scope.</summary>
    public async Task<HouseholdPrivateAssets?> GetPrivateAssetsAsync(Guid familyOfficeId, CancellationToken ct = default)
    {
        if (_fundStructureService is null)
            return null;
        var graph = await _fundStructureService
            .GetOrganizationStructureAsync(new OrganizationStructureQuery(ActiveOnly: true, AsOf: _timeProvider.GetUtcNow()), ct)
            .ConfigureAwait(false);
        var client = graph.Clients.FirstOrDefault(item => item.ClientId == familyOfficeId
            && (item.ClientSegmentKind is ClientSegmentKind.FamilyOffice or ClientSegmentKind.IndividualInvestor));
        if (client is null)
            return null;

        var relevant = SelectRelevantGraph(graph, client, []);
        PrivateAssetOwner[] possible =
        [
            new(client.ClientId, client.Name, AccessScopeKindDto.Client),
            .. relevant.LegalEntities.Select(static node => new PrivateAssetOwner(node.EntityId, node.Name, AccessScopeKindDto.LegalEntity)),
            .. relevant.Funds.Select(static node => new PrivateAssetOwner(node.FundId, node.Name, AccessScopeKindDto.Fund))
        ];
        // An asset may already hang from a record that is not offered for new ones.
        var owners = possible
            .Concat(relevant.Sleeves.Select(static node => new PrivateAssetOwner(node.SleeveId, node.Name, AccessScopeKindDto.Sleeve)))
            .Concat(relevant.Vehicles.Select(static node => new PrivateAssetOwner(node.VehicleId, node.Name, AccessScopeKindDto.Vehicle)))
            .Concat(relevant.Portfolios.Select(static node => new PrivateAssetOwner(node.InvestmentPortfolioId, node.Name, AccessScopeKindDto.InvestmentPortfolio)))
            .Concat(relevant.Accounts.Select(static node => new PrivateAssetOwner(node.AccountId, node.DisplayName, AccessScopeKindDto.Account)))
            .Concat(relevant.Business is { } business
                ? [new PrivateAssetOwner(business.BusinessId, business.Name, AccessScopeKindDto.Business)] : [])
            .DistinctBy(static owner => owner.OwnerId).ToDictionary(static owner => owner.OwnerId);
        var assets = PrivateAssetAssignments(relevant)
            .Select(assignment => new PrivateAssetIdentity(assignment.AssignmentId, assignment.AssignmentReference, owners[assignment.NodeId]))
            .ToArray();
        return new HouseholdPrivateAssets(client.ClientId, client.BaseCurrency, assets, possible);
    }

    private static IEnumerable<FundStructureAssignmentDto> PrivateAssetAssignments(RelevantFamilyGraph graph)
        => graph.Assignments
            .Where(static assignment => assignment.AssignmentType.Equals(PrivateAssetAssignmentType, StringComparison.OrdinalIgnoreCase))
            .OrderBy(static assignment => assignment.AssignmentReference, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static assignment => assignment.AssignmentId);

    private async Task<IReadOnlyList<PrivateAssetSummaryDto>> BuildPrivateAssetsAsync(
        RelevantFamilyGraph graph, DateOnly asOfDate, List<string> warnings, CancellationToken ct)
    {
        var assignments = PrivateAssetAssignments(graph).ToArray();
        if (assignments.Length == 0)
        {
            warnings.Add("No private asset marks are configured for the family-office entity graph.");
            return [];
        }

        IReadOnlyDictionary<Guid, PrivateAssetValuationStanding> standings = new Dictionary<Guid, PrivateAssetValuationStanding>();
        if (_privateValuations is not null)
        {
            try
            {
                standings = await _privateValuations(assignments.Select(static item => item.AssignmentId).ToArray(), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or DbException)
            {
                warnings.Add("Private asset valuations could not be read, so those values are not included in household totals.");
            }
        }

        var assets = assignments.Select(assignment => BuildPrivateAsset(assignment,
            standings.GetValueOrDefault(assignment.AssignmentId) ?? PrivateAssetValuationStanding.None, graph.Client.BaseCurrency, asOfDate)).ToArray();
        AddPrivateValuationWarnings(assets, graph.Client.BaseCurrency, warnings);
        return assets;
    }

    private static PrivateAssetSummaryDto BuildPrivateAsset(
        FundStructureAssignmentDto assignment, PrivateAssetValuationStanding standing, string baseCurrency, DateOnly asOfDate)
    {
        var isCurrent = standing.State == PrivateAssetValuationStates.Current;
        // A value nobody can show the document for is reported as unknown everywhere, not only left out of the total.
        var shown = standing.State == PrivateAssetValuationStates.DocumentUnavailable ? null : standing.Current;
        return new PrivateAssetSummaryDto(
            PrivateAssetId: assignment.AssignmentId.ToString("D"),
            EntityId: assignment.NodeId.ToString("D"),
            DisplayName: assignment.AssignmentReference,
            AssetType: "PrivateAsset",
            Currency: shown?.Currency ?? baseCurrency,
            CurrentValue: shown is null ? 0m : decimal.Parse(shown.Value, CultureInfo.InvariantCulture),
            CommitmentAmount: null,
            CalledCapital: null,
            DistributedCapital: null,
            ValuationMethod: standing.Current?.Method,
            SourceSystem: standing.Current is null ? "fund-structure-assignment" : "private-asset-valuation",
            SourceDocumentId: standing.Current?.Document.DocumentId,
            AsOfDate: standing.Current?.ValuationDate ?? asOfDate,
            ValuationDate: standing.Current?.ValuationDate,
            EvidenceCompleteness: isCurrent ? "Complete" : standing.Current is null ? "Missing" : "Partial",
            ReconciliationStatus: isCurrent ? DocumentedStatus : "NotReconciled",
            LastReviewedBy: null,
            LastReviewedAtUtc: null,
            ValuationState: standing.State,
            IsInTotal: standing.CountsInTotal(baseCurrency),
            ValuationAgeDays: standing.AgeDays);
    }

    private static void AddPrivateValuationWarnings(IReadOnlyList<PrivateAssetSummaryDto> assets, string baseCurrency, List<string> warnings)
    {
        int Count(string state) => assets.Count(asset => asset.ValuationState == state);
        if (Count(PrivateAssetValuationStates.NoValuation) is > 0 and var unvalued)
            warnings.Add($"{unvalued} private asset(s) have no documented valuation; their value is unknown and is not included in household totals.");
        if (Count(PrivateAssetValuationStates.DocumentUnavailable) is > 0 and var undocumented)
            warnings.Add($"{undocumented} private asset valuation(s) are not included in household totals because the document behind them is missing or has changed.");
        if (Count(PrivateAssetValuationStates.Stale) is > 0 and var stale)
            warnings.Add($"{stale} private asset valuation(s) are more than {PrivateAssetValuationPolicy.StaleAfterDays} days old; they stay in household totals until replaced.");
        var other = assets.Where(static asset => !asset.IsInTotal
            && (asset.ValuationState is PrivateAssetValuationStates.Current or PrivateAssetValuationStates.Stale)).ToArray();
        if (other.Length > 0)
            warnings.Add($"{other.Length} private asset(s) are valued in {string.Join(", ", other.Select(static asset => asset.Currency).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))}, which is not converted to {baseCurrency}; they are not included in household totals.");
    }
}
