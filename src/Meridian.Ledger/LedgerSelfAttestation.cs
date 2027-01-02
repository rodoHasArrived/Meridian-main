using Meridian.Contracts.Ledger;

namespace Meridian.Ledger;

/// <summary>Whether one person prepared and approved a posted journal, whichever step recorded it.</summary>
public static class LedgerSelfAttestation
{
    public static bool Applies(JournalEntryMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return metadata.PreparerAttestation is not null
            || LedgerAccountOpeningMetadata.IsSelfAttested(metadata)
            || LedgerStatementTradeMetadata.IsSelfAttested(metadata)
            || metadata.Tags?.GetValueOrDefault(SelfAttestedStep.JournalTag) == SelfAttestedStep.JournalTagValue;
    }
}
