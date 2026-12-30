using Meridian.Contracts.Integrity;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;

namespace Meridian.FinancialOperations.Reconciliation.Connectors;

/// <summary>
/// One retained statement import. <paramref name="IncompleteReason"/> is null only when the retained
/// source still reads to exactly the rows that were imported, so nothing was left out of them.
/// </summary>
public sealed record StatementHoldingEvidence(
    CanonicalStatementImport Import,
    StatementCanonicalEvidenceArtifact Artifact,
    string? IncompleteReason)
{
    /// <summary>
    /// The imported rows. When the source was read again to the same rows, they also carry its instrument terms.
    /// </summary>
    public IReadOnlyList<StatementCanonicalRecord> Records { get; init; } = Artifact.Records;
}

/// <summary>
/// Reads a statement import and proves whether its rows are the whole statement. A review can exclude
/// rows, and the retained rows alone do not show it, so the original file is read again and compared.
/// </summary>
public sealed class StatementHoldingEvidenceReader(
    ICanonicalStatementStore statements,
    IStatementRunWorkflowService workflow,
    StatementCanonicalEvidenceReader evidence,
    StatementConnectorRegistry connectors)
{
    public async Task<StatementHoldingEvidence?> ReadAsync(string importId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(importId);
        var retained = await statements.GetImportAsync(importId, ct).ConfigureAwait(false);
        if (retained is null || !string.Equals(retained.Import.ImportId, importId, StringComparison.OrdinalIgnoreCase))
            return null;

        var import = retained.Import;
        var artifact = await evidence.ReadImportAsync(import, ct).ConfigureAwait(false);
        if (artifact is null)
            return null;
        var (gap, records) = await ReadSourceAgainAsync(import, artifact, ct).ConfigureAwait(false);
        return new StatementHoldingEvidence(import, artifact, gap) { Records = records ?? artifact.Records };
    }

    private async Task<(string? Gap, IReadOnlyList<StatementCanonicalRecord>? Records)> ReadSourceAgainAsync(
        CanonicalStatementImport import, StatementCanonicalEvidenceArtifact artifact, CancellationToken ct)
    {
        if (await workflow.IsIncompleteAsync(import.ImportId, ct).ConfigureAwait(false))
            return ("The import did not finish. Resume the statement run first.", null);
        if (await evidence.ReadSourceAsync(import, ct).ConfigureAwait(false) is not { } source)
            return ("The original statement file is no longer retained, so its rows cannot be checked.", null);

        IStatementConnector connector;
        try
        {
            connector = connectors.Resolve(artifact.ConnectorId);
        }
        catch (NotSupportedException)
        {
            return ("This kind of import cannot be read again, so it cannot be shown to be a complete statement.", null);
        }

        var parsed = await connector.ParseAsync(
            new StatementSourceDocument(import.OriginalFileName, source, artifact.ProfileId, import.ExternalAccountId)
            {
                StatementSelector = artifact.SelectedStatement?.Selector
            }, ct).ConfigureAwait(false);
        var rows = StatementImportService.RenderCanonicalArtifact(parsed.Records, parsed.SelectedStatement?.Selector);
        return parsed.HasErrors
            || !string.Equals(Sha256Digest.ComputeUtf8(rows), import.CanonicalArtifactHash, StringComparison.OrdinalIgnoreCase)
            ? ("The imported rows are not the whole statement: rows were excluded or changed in review, or the file mapping has changed since. Import the complete statement again.", null)
            : (null, parsed.Records);
    }
}
