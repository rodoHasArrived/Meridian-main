using Meridian.Execution.Sdk;

namespace Meridian.Execution.Services;

/// <summary>Reads the current base currency of an account authorized by the host.</summary>
public delegate Task<string?> ResolvePaperAccountCurrency(Guid accountId, CancellationToken ct);

public sealed partial class PaperSessionPersistenceService
{
    // Native per-account journals serve hosts without trade-fill posting. A host that posts fills
    // (Postgres or file-backed) binds every session to its posting scope instead.
    internal bool SupportsNativeOrderRouting => _store is { SupportsJournalBatches: true } && _accountingContext is null;

    internal bool IsNativeDurableSession(string sessionId) =>
        CurrentSessions.TryGetValue(sessionId, out var session) && session.JournalCurrency is not null;

    // Called before the local simulator admits work. Session IDs on OrderState are process-local,
    // so join to retained attempts, never to a client order ID alone.
    internal async Task RecoverOrderHistoryAsync(
        IReadOnlyDictionary<(Guid? Account, string Order, Guid? Attempt), OrderState> settled, CancellationToken ct)
    {
        if (_store is null)
            return;
        await InitialiseAsync(ct).ConfigureAwait(false);
        foreach (var session in CurrentSessions.Values)
        {
            OrderState[] pending;
            lock (session.SyncRoot)
            {
                if (!session.IsActive || HasHistoricalAccountingScope(session) || session.AccountingUnavailableReason is not null)
                    continue;
                pending = session.OrderHistory
                    .GroupBy(s => (s.FundAccountId, s.OrderId, s.JournalAttemptId))
                    .Where(group => settled.TryGetValue(group.Key, out var marker) &&
                        group.All(s => OrderStatusFacts.IsWorking(s.Status) && s.FilledQuantity <= marker.FilledQuantity))
                    .Select(group => settled[group.Key]).ToArray();
            }
            foreach (var state in pending)
            {
                // Once a history append starts, publish it to the in-memory session before honoring
                // startup cancellation so a retry sees the terminal state.
                ct.ThrowIfCancellationRequested();
                await RecordOrderUpdateAsync(session.SessionId, state, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    internal async Task<string> ReserveNativeOrderAsync(OrderRequest request, OrderSubmissionAuthority authority,
        string? selectedSessionId, string orderId, CancellationToken ct)
    {
        using var operation = EnterOperation(ct);
        ct = operation.Token;
        await InitialiseAsync(ct).ConfigureAwait(false);
        if (request.FundAccountId != authority.AccountGrant?.FundAccountId)
            throw new InvalidOperationException("The paper order must carry authority for the selected account.");
        var accountId = authority.AccountGrant?.FundAccountId.ToString("D") ?? PaperTradingPortfolio.DefaultAccountId;

        var sessionId = selectedSessionId;
        if (IsStrategyRunSessionId(sessionId) && (!request.IntentId.HasValue
            || authority.Origin != OrderCommandOrigin.StrategyRun || authority.RunId is not { } runId
            || sessionId != authority.SessionId || sessionId != GetStrategyRunSessionId(runId)))
            throw new InvalidOperationException("The selected paper session requires authority for its strategy run.");

        if (string.IsNullOrWhiteSpace(sessionId))
        {
            var session = await CreateSessionAsync(new CreatePaperSessionDto("paper-account", "Paper account")
            {
                FinancialAccountId = accountId
            }, isAccountDefault: true, ct).ConfigureAwait(false);
            sessionId = session.SessionId;
        }
        else if (authority.AccountGrant is { } grant)
        {
            await RequireNativeAccountCurrencyAsync(grant.FundAccountId, ct).ConfigureAwait(false);
        }

        var gate = GetSessionGate(sessionId);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!CurrentSessions.TryGetValue(sessionId, out var retained))
                throw new InvalidOperationException("The selected paper session is unavailable for this account.");
            lock (retained.SyncRoot)
            {
                if (!retained.IsActive || retained.JournalCurrency is null
                    || !string.Equals(retained.FinancialAccountId ?? PaperTradingPortfolio.DefaultAccountId,
                        accountId, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The selected paper session is unavailable for this account.");
                if ((retained.MatchingModelVersion == PaperMatching.PaperOrderMatchingPolicy.SharedMatchingModelVersion)
                    != (_matchingModelVersion == PaperMatching.PaperOrderMatchingPolicy.SharedMatchingModelVersion))
                    throw new InvalidOperationException("Shared liquidity settings changed. Start a new paper session before placing orders.");
                EnsureDurableEffectCanProceed(retained);
                if (!retained.NativeOrderReservations.Add(orderId))
                    throw new InvalidOperationException("The paper session already has a working order with this identity.");
            }
            return sessionId;
        }
        finally { gate.Release(); }
    }

    private async Task RequireNativeAccountCurrencyAsync(Guid accountId, CancellationToken ct)
    {
        var currency = _resolveAccountCurrency is null
            ? null
            : await _resolveAccountCurrency(accountId, ct).ConfigureAwait(false);
        if (!string.Equals(currency, NativeJournalCurrency, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Native paper sessions require an authorized account with {NativeJournalCurrency} base currency.");
    }
}
