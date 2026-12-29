using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;

namespace Meridian.FinancialOperations.Ledger;

/// <summary>One shared row identity for posted comparisons and their source explanations.</summary>
public static class PostedComparisonAccountIdentity
{
    public static string CreateKey(LedgerJournalEntryLineDto line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
        {
            line.AccountName,
            line.AccountType,
            line.SecurityId,
            Symbol = line.SecurityId.HasValue ? null : line.Symbol,
            FinancialAccountId = line.FinancialAccountId?.ToUpperInvariant(),
            Dimensions = line.Dimensions is null ? null : line.Dimensions with
            {
                ExternalGlDimensions = line.Dimensions.ExternalGlDimensions
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .ToDictionary(pair => pair.Key, pair => pair.Value)
            }
        }));
    }
}
