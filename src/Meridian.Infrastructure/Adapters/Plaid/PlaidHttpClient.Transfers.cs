using System.Globalization;
using System.Text.Json.Serialization;
using Meridian.Contracts.Plaid;

namespace Meridian.Infrastructure.Adapters.Plaid;

public sealed partial class PlaidHttpClient
{
    /// <summary>Reads one transfer by its id. This call never creates, changes, or cancels a transfer.</summary>
    public async Task<PlaidTransferObservation> GetTransferAsync(
        PlaidClientCredentials credentials,
        string transferId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transferId);
        var transfer = (await PostAsync<TransferGetResponse>(
                credentials,
                "/transfer/get",
                new
                {
                    client_id = credentials.ClientId,
                    secret = credentials.Secret,
                    transfer_id = transferId
                },
                ct)
            .ConfigureAwait(false)).Transfer;
        if (transfer is null || !string.Equals(transfer.Id, transferId, StringComparison.Ordinal))
            throw new InvalidDataException("Plaid returned a transfer other than the one requested.");
        return Observe(transfer);
    }

    /// <summary>
    /// Reads the transfer created from one authorization, for a submission whose answer was lost. Plaid
    /// takes either identifier, never both. A refusal is not proof that no transfer exists.
    /// </summary>
    public async Task<PlaidTransferObservation> GetTransferByAuthorizationAsync(
        PlaidClientCredentials credentials,
        string authorizationId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(authorizationId);
        var transfer = (await PostAsync<TransferGetResponse>(
                credentials,
                "/transfer/get",
                new
                {
                    client_id = credentials.ClientId,
                    secret = credentials.Secret,
                    authorization_id = authorizationId
                },
                ct)
            .ConfigureAwait(false)).Transfer;
        if (string.IsNullOrWhiteSpace(transfer?.Id) || !string.Equals(transfer.AuthorizationId, authorizationId, StringComparison.Ordinal))
            throw new InvalidDataException("Plaid returned a transfer for another authorization.");
        return Observe(transfer);
    }

    private static PlaidTransferObservation Observe(TransferDetail transfer)
    {
        if (string.IsNullOrWhiteSpace(transfer.Status))
            throw new InvalidDataException("Plaid returned a transfer without a status.");

        decimal? amount = null;
        if (transfer.Amount is not null)
        {
            amount = decimal.TryParse(transfer.Amount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : throw new InvalidDataException("Plaid returned a transfer amount that is not a number.");
        }

        return new PlaidTransferObservation(
            transfer.Id!,
            transfer.Status,
            transfer.AuthorizationId,
            transfer.AccountId,
            transfer.Type,
            amount,
            transfer.FailureReason?.FailureCode,
            transfer.FailureReason?.Description);
    }

    private sealed record TransferGetResponse(
        [property: JsonPropertyName("transfer")] TransferDetail? Transfer);

    private sealed record TransferDetail(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("status")] string? Status,
        [property: JsonPropertyName("authorization_id")] string? AuthorizationId,
        [property: JsonPropertyName("account_id")] string? AccountId,
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("amount")] string? Amount,
        [property: JsonPropertyName("failure_reason")] TransferFailureReason? FailureReason);

    private sealed record TransferFailureReason(
        [property: JsonPropertyName("failure_code")] string? FailureCode,
        [property: JsonPropertyName("description")] string? Description);
}
