using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.FinancialOperations.Reconciliation.Connectors.Alpaca;

namespace Meridian.FinancialOperations.Reconciliation.Financing;

public sealed partial class FinancingCostReadService
{
    /// <summary>
    /// The comparison cannot inherit a provider inferred from an unrelated statement. Require an
    /// exact account on the original connector and retain the existing correction and deduplication rules.
    /// </summary>
    public async Task<FinancingCostCenterDto> GetLinkedMarginChargesAsync(
        IStatementRunWorkflowService workflow, BrokerageAccountLinkRecordDto link, DateOnly date,
        Func<FinancingEvidenceOwner, bool> isAccountVisible, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(isAccountVisible);
        if (link.LinkId == Guid.Empty || link.FundAccountId == Guid.Empty || link.EffectiveFrom == default ||
            string.IsNullOrWhiteSpace(link.ProviderId) || string.IsNullOrWhiteSpace(link.ExternalAccountId) ||
            !string.Equals(link.Environment, "live", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("An explicit live account link is required.", nameof(link));
        // A sidecar can exist after a crash before import. Start from committed imports and
        // verify their canonical hashes, including later statements that might correct the date.
        var linked = new List<StatementCanonicalEvidenceEnvelope>();
        var newer = new Dictionary<string, (DateTimeOffset Imported, StatementCanonicalRecord Row)>(StringComparer.Ordinal);
        var imports = await workflow.ListImportsAsync(ct).ConfigureAwait(false);
        foreach (var import in imports.OrderByDescending(item => item.ImportedAtUtc).ThenBy(item => item.ImportId, StringComparer.Ordinal))
        {
            if (!Guid.TryParse(import.FundAccountId, out var id) || id != link.FundAccountId ||
                !string.Equals(import.Broker, "broker", StringComparison.OrdinalIgnoreCase) ||
                import.ExternalAccountId != link.ExternalAccountId || import.ImportedAtUtc < link.EffectiveFrom ||
                import.MappingProfileId != StatementMappingProfileRegistry.CanonicalCsvV1ProfileId)
                continue;
            // Direct canonical CSV input has no transformed source or connector sidecar.
            if (string.Equals(import.SourceFileHash, import.CanonicalArtifactHash, StringComparison.OrdinalIgnoreCase) &&
                Meridian.Contracts.Integrity.Sha256Digest.IsWellFormed(import.SourceFileHash))
                continue;
            var envelope = await evidenceReader.ReadImportEnvelopeAsync(import, ct).ConfigureAwait(false)
                ?? throw new InvalidDataException("A committed statement's evidence is unavailable.");
            var statement = envelope.Artifact;
            if (!MatchesStatement(statement, link))
                continue;

            // Activity metadata is stored alongside canonical rows. The debit itself must be
            // backed by an unambiguous hashed row for the same account, day, currency and event.
            if (statement.ExecutedMappingFingerprint is null && import.ExecutedMappingFingerprint is not null)
                throw new InvalidDataException("The retained statement has lost its mapping evidence.");
            var indexed = statement.Records.ToLookup(row => row.ExternalTransactionId, StringComparer.Ordinal);
            var entries = (statement.ActivityEvents ?? []).ToLookup(e => e.EventId, StringComparer.Ordinal);
            foreach (var row in statement.Records.Where(r => r.ActivitySubtype == nameof(BrokerageActivitySubtype.MarginInterest)))
            {
                if (string.IsNullOrWhiteSpace(row.ExternalTransactionId) || entries[row.ExternalTransactionId].Count() != 1 ||
                    entries[row.ExternalTransactionId].Single().Subtype != BrokerageActivitySubtype.MarginInterest)
                    throw new InvalidDataException("The retained interest activity is incomplete.");
            }
            var effective = new List<BrokerageActivityEventDto>();
            foreach (var activity in statement.ActivityEvents ?? [])
            {
                if (activity.Subtype != BrokerageActivitySubtype.MarginInterest)
                    continue;
                var records = indexed[activity.EventId].ToArray();
                if (string.IsNullOrWhiteSpace(activity.EventId) || records.Length != 1 ||
                    records[0].Account != link.ExternalAccountId || records[0].CashAmount != activity.NetAmount ||
                    records[0].TradeDate != DateOnly.FromDateTime(activity.EffectiveAt.UtcDateTime) ||
                    NormalizeCurrency(records[0].Currency) is not { } stated ||
                    NormalizeCurrency(activity.Currency) != stated ||
                    records[0].ActivitySubtype != nameof(BrokerageActivitySubtype.MarginInterest) ||
                    records[0].ActivityCategory != activity.Category.ToString() || records[0].ProviderActivityCode != activity.ProviderCode ||
                    activity.Metadata?.GetValueOrDefault(BrokerageActivityMetadataKeys.AccountId) is { } explicitId && explicitId != link.ExternalAccountId ||
                    activity.Metadata?.GetValueOrDefault(BrokerageActivityMetadataKeys.ProviderActivityCode) is { } code && code != activity.ProviderCode)
                    throw new InvalidDataException("An interest charge differs from its retained statement row.");
                // For one proven account the newest statement wins even when a correction changes
                // the currency, transaction kind or date. Refuse conflicting simultaneous versions.
                if (!newer.TryGetValue(activity.EventId, out var next))
                    effective.Add(activity);
                else if (next.Imported == import.ImportedAtUtc && next.Row != records[0])
                    throw new InvalidDataException("The interest event has two simultaneous versions.");
            }
            foreach (var row in statement.Records.Where(row => row.Account == link.ExternalAccountId &&
                !string.IsNullOrWhiteSpace(row.ExternalTransactionId)))
            {
                if (newer.TryGetValue(row.ExternalTransactionId!, out var version) &&
                    version.Imported == import.ImportedAtUtc && version.Row != row &&
                    version.Row.ActivitySubtype == nameof(BrokerageActivitySubtype.MarginInterest))
                    throw new InvalidDataException("The interest event has two simultaneous versions.");
                newer.TryAdd(row.ExternalTransactionId!, (import.ImportedAtUtc, row));
            }
            linked.Add(envelope with { Artifact = statement with { ActivityEvents = effective } });
        }
        return await ReadAsync(true, date, date, isAccountVisible, link, linked, ct).ConfigureAwait(false);
    }

    private static bool MatchesStatement(StatementCanonicalEvidenceArtifact statement, BrokerageAccountLinkRecordDto link)
    {
        if (!Guid.TryParse(statement.FundAccountId, out var account) || account != link.FundAccountId ||
            statement.RetainedAtUtc < link.EffectiveFrom)
            return false;

        var provider = statement.ConnectorId == AlpacaActivityStatementConnector.ConnectorId
            ? "alpaca" : statement.ConnectorId;
        if (!string.Equals(provider, link.ProviderId, StringComparison.OrdinalIgnoreCase))
            return false;
        if (statement.AccountSnapshots is { Count: > 0 } snapshots)
            return snapshots.Count == 1 && snapshots[0].AccountId == link.ExternalAccountId &&
                string.Equals(snapshots[0].ProviderId, link.ProviderId, StringComparison.OrdinalIgnoreCase);
        // A bounded Alpaca activity fetch can contain no balance section. Its records still name the account.
        if (statement.ConnectorId != AlpacaActivityStatementConnector.ConnectorId)
            return false;
        var identifiers = (statement.Records ?? []).Where(row => !string.IsNullOrWhiteSpace(row.Account))
            .Select(row => row.Account).Distinct(StringComparer.Ordinal).ToArray();
        return identifiers.Length == 1 && identifiers[0] == link.ExternalAccountId;
    }
}
