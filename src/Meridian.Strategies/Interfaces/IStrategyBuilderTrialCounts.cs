namespace Meridian.Strategies.Interfaces;

/// <summary>Reads how many distinct variants Strategy Builder has counted for a saved definition.</summary>
public interface IStrategyBuilderTrialCounts
{
    /// <summary>The count, which may be zero, or null when the record cannot be read and the count is unknown.</summary>
    Task<int?> CountAsync(string tenantId, string companyId, string definitionId, CancellationToken ct = default);
}
