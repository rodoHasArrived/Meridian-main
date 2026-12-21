using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;

namespace Meridian.Contracts.Integrations;

/// <summary>Trusted source records for one bank account. Used inside reconciliation, never as a ledger population.</summary>
public sealed record BankStatementMovement(
    int Ordinal, Guid LineId, DateOnly Date, DateOnly ValueDate, decimal Amount, string? ExternalId, string? Reference);

public sealed record BookedBankActivity(
    Guid ReceiptId, Guid BatchId, Guid LineId, int Revision, DateOnly Date, decimal Amount, string TransactionId);

public sealed record StatementBankActivity(
    Guid AccountId, string Currency, string SourceDigest, Guid ReceiptId, Guid BatchId, int Revision,
    DateOnly StatementDate, bool Current, bool FeedConnected,
    IReadOnlyList<BankStatementMovement> Movements, IReadOnlyList<BookedBankActivity> Booked)
{
    [JsonIgnore]
    public string Digest => Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
    {
        AccountId,
        Currency,
        SourceDigest,
        ReceiptId,
        BatchId,
        Revision,
        StatementDate,
        Current,
        FeedConnected,
        Statement = Movements.OrderBy(m => m.Ordinal),
        Feed = Booked.OrderBy(m => m.LineId)
    }));
}
