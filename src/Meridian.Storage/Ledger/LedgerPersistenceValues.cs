using System.Text.Json;
using Meridian.Ledger;
using Npgsql;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Storage.Ledger;

/// <summary>Shared database bindings and conversions for ledger rows.</summary>
internal static class LedgerPersistenceValues
{
    internal static string RequireLineageText(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new LedgerValidationException($"{parameterName} is required for basis-aware ledger lineage.");
        }

        return value.Trim();
    }

    /// <summary>
    /// Binds the account key column (<c>account_security_id</c>). Typed so SQL may test it for null:
    /// a SecurityId-keyed account matches on SecurityId alone, a legacy account on its ticker
    /// when the security identifier is null.
    /// </summary>
    internal static void AddAccountSecurityIdParameter(NpgsqlParameterCollection parameters, LedgerAccount account, string name = "account_security_id")
        => parameters.Add(new NpgsqlParameter(name, NpgsqlTypes.NpgsqlDbType.Uuid)
        {
            Value = account.SecurityId is { } securityId ? securityId : DBNull.Value
        });

    internal static LedgerLineDimensionSet? CanonicalizeLineDimensions(LedgerLineDimensionSet? dimensions)
    {
        if (dimensions is null)
        {
            return null;
        }

        var externalGlDimensions = NormalizeExternalGlDimensions(dimensions.ExternalGlDimensions);
        var canonical = new LedgerLineDimensionSet(
            FundId: NormalizeOptional(dimensions.FundId),
            EntityId: NormalizeOptional(dimensions.EntityId),
            SleeveId: NormalizeOptional(dimensions.SleeveId),
            StrategyId: NormalizeOptional(dimensions.StrategyId),
            InvestorId: NormalizeOptional(dimensions.InvestorId),
            CapitalAccountId: NormalizeOptional(dimensions.CapitalAccountId),
            InstrumentId: dimensions.InstrumentId,
            TaxLotId: NormalizeOptional(dimensions.TaxLotId),
            CostCenterId: NormalizeOptional(dimensions.CostCenterId),
            CounterpartyId: NormalizeOptional(dimensions.CounterpartyId),
            ExternalGlDimensions: externalGlDimensions,
            OrganizationId: NormalizeOptional(dimensions.OrganizationId),
            PortfolioId: NormalizeOptional(dimensions.PortfolioId),
            BookId: NormalizeOptional(dimensions.BookId),
            AccountId: NormalizeOptional(dimensions.AccountId),
            CustomerId: NormalizeOptional(dimensions.CustomerId),
            VendorId: NormalizeOptional(dimensions.VendorId),
            ProjectId: NormalizeOptional(dimensions.ProjectId))
        {
            PositionId = dimensions.PositionId,
            IntercompanyAgreementId = dimensions.IntercompanyAgreementId,
            IntercompanyAgreementVersion = dimensions.IntercompanyAgreementVersion,
            AccountingArrangementId = NormalizeOptional(dimensions.AccountingArrangementId),
            AccountingArrangementRevisionId = NormalizeOptional(dimensions.AccountingArrangementRevisionId),
            ChartAccountNodeId = NormalizeOptional(dimensions.ChartAccountNodeId),
            AccountBindingRevisionId = NormalizeOptional(dimensions.AccountBindingRevisionId),
            IntercompanyTransactionId = NormalizeOptional(dimensions.IntercompanyTransactionId)
        };

        return HasAnyLineDimension(canonical) ? canonical : null;
    }

    private static IReadOnlyDictionary<string, string> NormalizeExternalGlDimensions(IReadOnlyDictionary<string, string> dimensions)
        => dimensions
            .Select(static pair => new
            {
                Key = NormalizeOptional(pair.Key),
                Value = NormalizeOptional(pair.Value)
            })
            .Where(static pair => pair.Key is not null && pair.Value is not null)
            .GroupBy(static pair => pair.Key!, StringComparer.OrdinalIgnoreCase)
            .OrderBy(static group => group.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.First().Key!, static group => group.First().Value!, StringComparer.OrdinalIgnoreCase);

    private static bool HasAnyLineDimension(LedgerLineDimensionSet dimensions)
        => !string.IsNullOrWhiteSpace(dimensions.FundId) ||
           !string.IsNullOrWhiteSpace(dimensions.EntityId) ||
           !string.IsNullOrWhiteSpace(dimensions.SleeveId) ||
           !string.IsNullOrWhiteSpace(dimensions.StrategyId) ||
           !string.IsNullOrWhiteSpace(dimensions.InvestorId) ||
           !string.IsNullOrWhiteSpace(dimensions.CapitalAccountId) ||
           dimensions.InstrumentId.HasValue ||
           dimensions.PositionId.HasValue ||
           dimensions.IntercompanyAgreementId.HasValue ||
           dimensions.IntercompanyAgreementVersion.HasValue ||
           !string.IsNullOrWhiteSpace(dimensions.TaxLotId) ||
           !string.IsNullOrWhiteSpace(dimensions.CostCenterId) ||
           !string.IsNullOrWhiteSpace(dimensions.CounterpartyId) ||
           !string.IsNullOrWhiteSpace(dimensions.OrganizationId) ||
           !string.IsNullOrWhiteSpace(dimensions.PortfolioId) ||
           !string.IsNullOrWhiteSpace(dimensions.BookId) ||
           !string.IsNullOrWhiteSpace(dimensions.AccountId) ||
           !string.IsNullOrWhiteSpace(dimensions.CustomerId) ||
           !string.IsNullOrWhiteSpace(dimensions.VendorId) ||
           !string.IsNullOrWhiteSpace(dimensions.ProjectId) ||
           !string.IsNullOrWhiteSpace(dimensions.AccountingArrangementId) ||
           !string.IsNullOrWhiteSpace(dimensions.AccountingArrangementRevisionId) ||
           !string.IsNullOrWhiteSpace(dimensions.ChartAccountNodeId) ||
           !string.IsNullOrWhiteSpace(dimensions.AccountBindingRevisionId) ||
           !string.IsNullOrWhiteSpace(dimensions.IntercompanyTransactionId) ||
           dimensions.ExternalGlDimensions.Any(static pair => !string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value));

    internal static DateTimeOffset ReadUtcDateTimeOffset(NpgsqlDataReader reader, int ordinal)
    {
        var value = reader.GetDateTime(ordinal);
        if (value.Kind == DateTimeKind.Unspecified)
        {
            value = DateTime.SpecifyKind(value, DateTimeKind.Utc);
        }

        return new DateTimeOffset(value.ToUniversalTime(), TimeSpan.Zero);
    }

    internal static void AddAtomicBatchIdentityParameters(
        NpgsqlCommand databaseCommand,
        AtomicTaxLotJournalCommand command)
    {
        databaseCommand.Parameters.AddWithValue("mutation_batch_id", command.MutationBatchId);
        databaseCommand.Parameters.AddWithValue("journal_entry_id", command.Journal.Entry.JournalEntryId);
        databaseCommand.Parameters.AddWithValue("ledger_book_id", command.LedgerBookId);
        databaseCommand.Parameters.AddWithValue("source_event_id", command.SourceEventId);
        databaseCommand.Parameters.AddWithValue("idempotency_key", command.IdempotencyKey);
    }

    internal static LedgerTaxLotRecord DeserializeTaxLotSnapshot(string json, JsonSerializerOptions options)
        => JsonSerializer.Deserialize<LedgerTaxLotRecord>(json, options)
           ?? throw new InvalidOperationException("Stored atomic tax-lot snapshot is invalid.");
}
