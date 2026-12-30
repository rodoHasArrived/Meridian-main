using System.Text.Json;
using Meridian.Contracts.EntityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// The retained EDGAR research dataset behind one security's reported facts, or why there is none.
/// </summary>
/// <param name="Cik">The issuer's SEC Central Index Key, when the issuer link reached one.</param>
/// <param name="Dataset">The frozen research dataset; null when <paramref name="Problem"/> says why.</param>
/// <param name="Problem">Why reported facts cannot be read for the security.</param>
public sealed record StrategyBuilderReportedFacts(string? Cik, EdgarResearchDataset? Dataset, string? Problem)
{
    public SecurityIssuerLinkDto? IssuerLink { get; init; }
}

/// <summary>
/// Links a screened security to its issuer's retained EDGAR facts the way ADR-033 links them: the
/// security's issuer as of the screen date in the entity master, that issuer's CIK, and the
/// content-addressed research dataset retained for the CIK. A ticker is never used to guess a CIK,
/// and a dataset whose historical filing coverage was not verified is never read.
/// </summary>
public sealed class StrategyBuilderReportedFactSource(IEntityMasterStore? entities, IEdgarReferenceDataStore? edgar)
{
    /// <summary>True when both the entity master and the EDGAR store are configured.</summary>
    public bool IsAvailable => entities is not null && edgar is not null;

    /// <summary>The research dataset for <paramref name="securityId"/>'s issuer as of <paramref name="asOf"/>.</summary>
    /// <remarks>
    /// A store that cannot be read (an unreadable file, malformed JSON, or a dataset that fails its
    /// identity check) makes this one security's facts unavailable with the reason; it never fails
    /// the screen the other securities are in. Cancellation still propagates.
    /// </remarks>
    public async Task<StrategyBuilderReportedFacts> LoadAsync(Guid? securityId, DateOnly asOf, CancellationToken ct = default)
    {
        if (entities is null || edgar is null)
            return new(null, null, "No entity master or EDGAR store is configured, so reported facts cannot be read.");
        if (securityId is not { } id)
            return new(null, null, "The symbol is not identified in the Security Master, and reported facts are linked only through a security's issuer.");

        string? cik = null;
        try
        {
            return await LinkAsync(entities, edgar, id, asOf, found => cik = found, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            return new(cik, null, cik is null
                ? $"Could not read the issuer link for the security: {ex.Message}"
                : $"Could not read the reported facts retained for CIK {cik}: {ex.Message}");
        }
    }

    private static async Task<StrategyBuilderReportedFacts> LinkAsync(IEntityMasterStore entities, IEdgarReferenceDataStore edgar,
        Guid id, DateOnly asOf, Action<string> found, CancellationToken ct)
    {
        var link = await entities.GetIssuerAsync(id, asOf, ct).ConfigureAwait(false);
        if (link is null)
            return new(null, null, $"No issuer is linked to the security as of {asOf:yyyy-MM-dd}.");
        var issuer = await entities.GetEntityAsync(link.IssuerEntityId, ct).ConfigureAwait(false);
        if (issuer?.Cik is not { Length: > 0 } rawCik)
            return new(null, null, $"The linked issuer{(issuer is null ? "" : $" {issuer.LegalName}")} has no CIK, so its EDGAR filings cannot be identified.");

        var cik = EdgarIdentity.NormalizeCik(rawCik);
        if (cik.Length == 0)
            return new(null, null, $"The linked issuer's CIK '{rawCik}' is not a valid CIK.");
        found(cik);
        var facts = await edgar.LoadFactsAsync(cik, ct).ConfigureAwait(false);
        if (facts is null)
            return new(cik, null, $"No EDGAR facts are retained for CIK {cik}.");
        if (string.IsNullOrWhiteSpace(facts.ResearchDatasetId))
            return new(cik, null, $"The EDGAR facts retained for CIK {cik} were not frozen as a research dataset, because their historical filing coverage was not verified.");
        var dataset = await edgar.LoadResearchDatasetAsync(cik, facts.ResearchDatasetId, ct).ConfigureAwait(false);
        return dataset is null
            ? new(cik, null, $"The research dataset {facts.ResearchDatasetId} for CIK {cik} could not be read.")
            : new(cik, dataset, null) { IssuerLink = link };
    }
}
