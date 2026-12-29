using Meridian.DataIntegration.FinancialSync;
using System.Text.Json;
using Meridian.Application.Integrations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Plaid;
using Meridian.Storage.FundAccounts;

namespace Meridian.Ui.Shared.Services;

public sealed partial class PlaidWorkstationService
{
    internal async Task<PlaidSyncResult> SyncGovernedAsync(PlaidSyncRequest request, bool background,
        FinancialRecovery? recovery, CancellationToken ct)
    {
        if (_scopes is null || _syncStore is null || _fundAccountService is null)
            throw new InvalidOperationException("Governed synchronization requires durable financial storage.");
        var access = await _scopes.ResolveAsync(request.ItemId, background, ct).ConfigureAwait(false);
        var scope = access.Binding.Scope;
        var fingerprint = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
        {
            scope.Key,
            access.Accounts,
            request.SyncBalances,
            request.SyncTransactions,
            request.SyncInvestments,
            request.SyncIdentity
        }));
        var command = new FinancialSyncRequest(scope, request.CommandId ?? Guid.NewGuid(), access.Actor,
            fingerprint, access.Version, access.Accounts);
        await using var itemLease = await _repository.AcquireItemSyncLeaseAsync(scope.ItemId, ct).ConfigureAwait(false);
        // Ownership may change while another item operation holds the file lease.
        using (await _scopes.RecheckAsync(access, background, ct).ConfigureAwait(false))
        { }
        var item = await _repository.GetItemAsync(scope.ItemId, ct).ConfigureAwait(false) ?? throw PlaidSyncScopeResolver.Denied();
        var token = access.AccessToken(item);
        await _syncStore.VerifyAccountsAsync(command, ct).ConfigureAwait(false);
        var accounts = await _repository.ListAccountsAsync(scope.ItemId, ct).ConfigureAwait(false);
        var mapped = new List<PlaidAccountDto>();
        foreach (var binding in access.Accounts)
        {
            var links = accounts.Where(a => a.ItemId == item.ItemId && a.PlaidAccountId == binding.ExternalAccountId).ToArray();
            if (links.Length != 1 || (links[0].MeridianAccountId.HasValue && links[0].MeridianAccountId != binding.AccountId) ||
                (links[0].EntityId.HasValue && links[0].EntityId != binding.EntityId))
                throw PlaidSyncScopeResolver.Denied();
            mapped.Add(links[0] with { EntityId = binding.EntityId, MeridianAccountId = binding.AccountId });
        }
        if (request.SyncTransactions)
            item = await EnsureBaselineAsync(command, access, item, accounts, background, ct).ConfigureAwait(false);

        var warnings = new List<string>();
        var outcomes = new Dictionary<string, FinancialSyncStatus>();
        IReadOnlyList<PlaidBalanceOutcomeDto> balanceOutcomes = [];
        var holdings = 0;
        var investments = 0;
        var identities = 0;
        FinancialSyncResult? transactions = null;
        FinancialSyncRun? executed = null;
        var accessLost = false;

        async Task<IDisposable> Reauthorize(CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (accessLost)
                throw PlaidSyncScopeResolver.Denied();
            var current = await _repository.GetItemAsync(scope.ItemId, cancellation).ConfigureAwait(false);
            if (current is null || current.LinkedAt != item.LinkedAt || current.FinancialOwnerKey != item.FinancialOwnerKey ||
                access.AccessToken(current) != token)
                throw PlaidSyncScopeResolver.Denied();
            return await _scopes.RecheckAsync(access, background, cancellation).ConfigureAwait(false);
        }

        // This call holds the item lease, so a renewal cannot be undone by an older failure.
        async Task NoteAccessLostAsync()
        {
            accessLost = true;
            await RecordAccessLostAsync(item.ItemId).ConfigureAwait(false);
        }

        async Task<IReadOnlyList<AccountBalanceSnapshotDto>> ReadBalances(CancellationToken cancellation)
        {
            var prepared = new List<AccountBalanceSnapshotDto>();
            try
            {
                using (await Reauthorize(cancellation).ConfigureAwait(false))
                { }
                var balances = await _client.GetBalancesForItemAsync(access.Credentials, token, item.ItemId, cancellation).ConfigureAwait(false);
                balanceOutcomes = await RecordBalancesAsync(item, mapped, balances, access.Actor, warnings, cancellation, prepared)
                    .ConfigureAwait(false);
                outcomes["balances"] = prepared.Count == mapped.Count ? FinancialSyncStatus.Completed : FinancialSyncStatus.NeedsReview;
                return prepared;
            }
            catch (PlaidProviderException ex) when (ex.ItemAccessLost || ex.Kind == PlaidFailureKind.ConsentRequired)
            {
                if (ex.ItemAccessLost)
                    await NoteAccessLostAsync().ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                outcomes["balances"] = FinancialSyncStatus.Blocked;
                warnings.Add("Plaid access to balances requires review.");
                if (accessLost && request.SyncTransactions)
                    throw new FinancialActivityReadException(FinancialReadFailure.ConsentRequired);
                return [];
            }
            catch (Exception ex) when (IsIndependentReadFailure(ex, cancellation))
            {
                outcomes["balances"] = FinancialSyncStatus.Retryable;
                warnings.Add("Plaid balances were unavailable. Retry the balance stream.");
                return [];
            }
        }

        if (request.SyncTransactions)
        {
            var orchestrator = new FinancialSyncOrchestrator(_syncStore, _fundAccountService);
            var source = new PlaidActivitySource(scope, _client, access.Credentials, token, NoteAccessLostAsync);
            var run = await orchestrator.ExecuteAsync(command, source, Reauthorize,
                request.SyncBalances ? ReadBalances : null, recovery, ct).ConfigureAwait(false);
            if (run.IsReplay)
                return await _syncStore.ReplayStreamResponseAsync(scope, run, request, ct).ConfigureAwait(false);
            executed = run;
            transactions = new(run.RunId, run.Status, run.ReceiptId, run.Counts, run.Verification, run.FailureCode);
            outcomes["transactions"] = run.Status;
            if (run.Status != FinancialSyncStatus.Completed)
            {
                balanceOutcomes = [];
                if (request.SyncBalances)
                    outcomes["balances"] = FinancialSyncStatus.Blocked;
                warnings.Add("Transaction publication is incomplete. Inspect the synchronization run.");
            }
            else if (run.Verification == FinancialVerification.Variance)
                warnings.Add("The published activity differs from independent closing evidence. Review the variance.");
        }
        else if (request.SyncBalances)
        {
            var prepared = await ReadBalances(ct).ConfigureAwait(false);
            if (prepared.Count > 0)
            {
                using var authority = await Reauthorize(ct).ConfigureAwait(false);
                foreach (var balance in prepared)
                    await RecordUnlessStoredAsync(_fundAccountService, balance, access.Actor, ct).ConfigureAwait(false);
            }
        }

        if (request.SyncInvestments)
        {
            outcomes["investments"] = FinancialSyncStatus.Blocked;
            warnings.Add("Use a separately approved investment review to read holdings.");
        }
        if (request.SyncIdentity)
        {
            try
            {
                using (await Reauthorize(ct).ConfigureAwait(false))
                { }
                var owners = await _client.GetIdentityAsync(access.Credentials, token, ct).ConfigureAwait(false);
                using var authority = await Reauthorize(ct).ConfigureAwait(false);
                identities = await UpdateIdentityStatusAsync(item, mapped,
                    owners.Where(o => access.Binding.Accounts.ContainsKey(o.PlaidAccountId)).ToArray(), ct).ConfigureAwait(false);
                outcomes["identity"] = FinancialSyncStatus.Completed;
            }
            catch (UnauthorizedAccessException)
            {
                outcomes["identity"] = FinancialSyncStatus.Blocked;
                warnings.Add("Plaid identity access is no longer authorized.");
            }
            catch (PlaidProviderException ex) when (ex.ItemAccessLost || ex.Kind == PlaidFailureKind.ConsentRequired)
            {
                if (ex.ItemAccessLost)
                    await NoteAccessLostAsync().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                outcomes["identity"] = FinancialSyncStatus.Blocked;
                warnings.Add("Plaid access to identity information requires review.");
            }
            catch (Exception ex) when (IsIndependentReadFailure(ex, ct))
            {
                outcomes["identity"] = FinancialSyncStatus.Retryable;
                warnings.Add("Plaid identity observations are unavailable.");
            }
        }
        var result = new PlaidSyncResult(item.ItemId, balanceOutcomes.Count(o => o.Status == PlaidBalanceOutcomeStatusDto.Recorded),
            transactions?.ReceiptId is null ? 0 : transactions.Counts.Posted, holdings, investments, identities, DateTimeOffset.UtcNow, warnings)
        {
            BalanceOutcomes = balanceOutcomes,
            TransactionSync = transactions,
            StreamOutcomes = outcomes
        };
        if (executed is not null)
            await _syncStore.RecordStreamResponseAsync(scope, executed, result, ct).ConfigureAwait(false);
        return result;
    }

    private static bool IsIndependentReadFailure(Exception ex, CancellationToken ct) => !ct.IsCancellationRequested &&
        ex is HttpRequestException or InvalidDataException or JsonException or TaskCanceledException or TimeoutException;
}
