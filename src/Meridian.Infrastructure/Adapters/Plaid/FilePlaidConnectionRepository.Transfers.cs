using System.Text.Json;
using Meridian.Contracts.Plaid;

namespace Meridian.Infrastructure.Adapters.Plaid;

public sealed partial class FilePlaidConnectionRepository
{
    private string TransferWebhookPath => Path.Combine(_directory, "transfer-webhooks.jsonl");

    /// <summary>
    /// The latest record that describes a submitted transfer. Rejected and Blocked attempts never
    /// reached <c>/transfer/create</c>, so they do not replace an earlier submission.
    /// </summary>
    public static PlaidTransferResult? LatestSubmission(IReadOnlyList<PlaidTransferResult> records)
        => records.LastOrDefault(static record => record.Status is not
            (PlaidTransferStatusDto.Rejected or PlaidTransferStatusDto.Blocked
                or PlaidTransferStatusDto.Disabled or PlaidTransferStatusDto.PendingAuthorization));

    /// <summary>
    /// A payment that has reached Plaid may not start another transfer: a repeat could move money
    /// twice. That includes a returned, failed or cancelled transfer. Only an operator's retained
    /// finding that Plaid never created the transfer releases the payment.
    /// </summary>
    public static bool BlocksFurtherTransfers(IReadOnlyList<PlaidTransferResult> records)
        => LatestSubmission(records) is { Status: not PlaidTransferStatusDto.ConfirmedNotCreated };

    public async Task<PlaidTransferResult?> AppendTransferAsync(
        Guid pendingPaymentId,
        Func<IReadOnlyList<PlaidTransferResult>, PlaidTransferResult?> next,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        await using var lease = await AcquireTransferJournalLeaseAsync(ct).ConfigureAwait(false);
        var record = next(await ReadTransfersForPaymentAsync(pendingPaymentId, ct).ConfigureAwait(false));
        if (record is null)
            return null;
        if (record.PendingPaymentId != pendingPaymentId)
            throw new InvalidOperationException("A transfer record must belong to the payment it is appended for.");

        await AppendTransferAsync(record, CancellationToken.None).ConfigureAwait(false);
        return record;
    }

    public async Task<bool> TryAppendTransferWebhookAsync(PlaidWebhookEventDto webhook, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(webhook);
        await using var lease = await AcquireTransferJournalLeaseAsync(ct).ConfigureAwait(false);
        if ((await ReadTransferWebhooksAsync(ct).ConfigureAwait(false)).Any(seen => seen.EventId == webhook.EventId))
            return false;

        await _atomicFileWriter.AppendLinesAsync(
            TransferWebhookPath,
            [JsonSerializer.Serialize(webhook, TransferLineJsonOptions)],
            ct).ConfigureAwait(false);
        return true;
    }

    public async Task<DateTimeOffset?> GetLastTransferWebhookAtAsync(CancellationToken ct = default)
    {
        await using var lease = await AcquireTransferJournalLeaseAsync(ct).ConfigureAwait(false);
        return (await ReadTransferWebhooksAsync(ct).ConfigureAwait(false)).Max(static seen => (DateTimeOffset?)seen.ReceivedAt);
    }

    private async Task<IReadOnlyList<PlaidWebhookEventDto>> ReadTransferWebhooksAsync(CancellationToken ct)
    {
        if (!File.Exists(TransferWebhookPath))
            return [];

        return (await File.ReadAllLinesAsync(TransferWebhookPath, ct).ConfigureAwait(false))
            .Where(static line => !string.IsNullOrWhiteSpace(line))
            .Select(static line => JsonSerializer.Deserialize<PlaidWebhookEventDto>(line, TransferLineJsonOptions)
                ?? throw new InvalidDataException("A retained Plaid transfer notification could not be read."))
            .ToArray();
    }
}
