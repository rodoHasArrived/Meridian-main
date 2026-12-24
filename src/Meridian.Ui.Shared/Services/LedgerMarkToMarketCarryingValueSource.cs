using System.Globalization;
using Meridian.Application.Accounting;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Reads the requested ledger book's as-of trial balance once and returns the durable securities-account carrying
/// value for every requested security/account key within the requested entity. Missing accounts are explicit null results;
/// present zero-balance accounts remain zero.
///
/// <para>Journals retained before SecurityId keying hold a holding on ticker-keyed accounts. With a
/// <see cref="ISecurityResolver"/>, every such account whose ticker named the position's security
/// in the era it was posted in is part of the carrying value, so a holding renamed ABC → XYZ still
/// carries its ABC-era balance (Security Master review Priority 2 step 3). Without a resolver only the
/// account under the position's current ticker is merged, as before.</para>
///
/// <para>Fill journals without a recorded ledger scope carry no entity while valuation journals do. Lines without an entity
/// are therefore part of the requested entity's carrying value, unless another entity also posts to
/// the same account; then they cannot be attributed and stay out, as before.</para>
/// </summary>
public sealed class LedgerMarkToMarketCarryingValueSource(ILedgerJournalStore store, ISecurityResolver? resolver = null)
    : IMarkToMarketCarryingValueSource
{
    public async Task<IReadOnlyDictionary<MarkToMarketCarryingValueKey, MarkToMarketCarryingValue>> GetCarryingValuesAsync(
        MarkToMarketCarryingValueRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.LedgerBookId.HasValue || request.LedgerBookId.Value == Guid.Empty)
        {
            throw new InvalidOperationException("Daily valuation carrying-value hydration requires a ledger book id.");
        }

        var asOfUtc = request.AsOf.ToUniversalTime();
        var entityId = string.IsNullOrWhiteSpace(request.EntityId) ? null : request.EntityId.Trim();
        var dimensions = entityId is null ? null : new LedgerLineDimensionSet(EntityId: entityId);
        var trialBalance = await store
            .ReadTrialBalanceAsOfAsync(request.LedgerBookId.Value, asOfUtc, lineDimensions: dimensions, ct: ct)
            .ConfigureAwait(false);
        IReadOnlySet<LedgerAccount> unscopedAccounts = new HashSet<LedgerAccount>();
        if (entityId is not null)
        {
            (trialBalance, unscopedAccounts) = await IncludeUnscopedLinesAsync(
                request, trialBalance, entityId, asOfUtc, ct).ConfigureAwait(false);
        }

        var legacyOwners = await ResolveLegacyOwnersAsync(
                request.LedgerBookId.Value, trialBalance, asOfUtc, dimensions, unscopedAccounts, ct)
            .ConfigureAwait(false);
        var results = new Dictionary<MarkToMarketCarryingValueKey, MarkToMarketCarryingValue>();
        foreach (var position in request.Positions)
        {
            var key = MarkToMarketCarryingValueKey.FromPosition(position);
            // Carrying value is read from the SecurityId-keyed account (Security Master review F2).
            // Until a governed reclass moves them, journals retained before SecurityId keying hold
            // the same holding on ticker-keyed accounts, so those buckets are one carrying value.
            var account = LedgerAccounts.Securities(LedgerSecurityKey.From(key.SecurityId, key.Symbol), key.FinancialAccountId);
            var accountExists = trialBalance.TryGetValue(account, out var balance);
            var includesUnscoped = unscopedAccounts.Contains(account);
            if (key.SecurityId is { } securityId)
            {
                foreach (var legacy in LegacyAccountsFor(securityId, key, trialBalance, legacyOwners))
                {
                    balance += trialBalance[legacy];
                    accountExists = true;
                    includesUnscoped |= unscopedAccounts.Contains(legacy);
                }
            }
            var evidence = $"ledger://books/{request.LedgerBookId.Value:D}/accounts/{Uri.EscapeDataString(account.ToString())}/as-of/{Uri.EscapeDataString(asOfUtc.ToString("O", CultureInfo.InvariantCulture))}";
            if (entityId is not null)
                evidence += $"?entityId={Uri.EscapeDataString(entityId)}";
            if (includesUnscoped)
                evidence += "&includesUnscopedLines=true";
            results.Add(key, new MarkToMarketCarryingValue(
                accountExists ? balance : null,
                "durable-ledger-trial-balance",
                asOfUtc,
                evidence));
        }

        return results;
    }

    /// <summary>
    /// Adds the lines that name no entity to <paramref name="entityBalance"/> for each requested
    /// financial account's securities accounts that no other entity posts to.
    /// </summary>
    private async Task<(IReadOnlyDictionary<LedgerAccount, decimal> Balance, IReadOnlySet<LedgerAccount> Unscoped)> IncludeUnscopedLinesAsync(
        MarkToMarketCarryingValueRequest request,
        IReadOnlyDictionary<LedgerAccount, decimal> entityBalance,
        string entityId,
        DateTimeOffset asOfUtc,
        CancellationToken ct)
    {
        var bookId = request.LedgerBookId!.Value;
        var financialAccounts = request.Positions
            .Select(static position => MarkToMarketCarryingValueKey.FromPosition(position).FinancialAccountId ?? string.Empty)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var bookBalance = await store.ReadTrialBalanceAsOfAsync(bookId, asOfUtc, ct: ct).ConfigureAwait(false);
        var differing = bookBalance
            .Where(pair => pair.Key.Name == LedgerAccounts.SecuritiesAccountName
                && financialAccounts.Contains(pair.Key.FinancialAccountId ?? string.Empty)
                && pair.Value != entityBalance.GetValueOrDefault(pair.Key))
            .ToArray();
        var included = new HashSet<LedgerAccount>();
        if (differing.Length == 0)
            return (entityBalance, included);

        var lines = await EntitySecuritiesLines.ReadAsync(store, bookId, entityId, asOfUtc, ct).ConfigureAwait(false);
        var merged = new Dictionary<LedgerAccount, decimal>(entityBalance);
        foreach (var (account, balance) in differing)
        {
            if (!lines.TryGetValue(account, out var accountLines))
            {
                throw new InvalidOperationException(
                    $"Ledger account '{account}' has a balance outside entity '{entityId}' but no journal line explains it; the holding cannot be valued.");
            }

            if (accountLines.HasOtherEntities)
                continue;
            merged[account] = balance;
            included.Add(account);
        }

        return (merged, included);
    }

    /// <summary>
    /// The legacy ticker-keyed accounts that belong to <paramref name="securityId"/>: those whose
    /// ticker resolved to it in the era it was posted in, plus the account under the position's
    /// current ticker unless that ticker resolved to a different security. Throws when an account that
    /// may hold part of the security's balance is ambiguous.
    /// </summary>
    private static IEnumerable<LedgerAccount> LegacyAccountsFor(
        Guid securityId,
        MarkToMarketCarryingValueKey key,
        IReadOnlyDictionary<LedgerAccount, decimal> trialBalance,
        IReadOnlyDictionary<LedgerAccount, CanonicalSecurityResolution>? legacyOwners)
    {
        var current = LedgerAccounts.Securities(LedgerSecurityKey.Unresolved(key.Symbol), key.FinancialAccountId);
        if (legacyOwners is null)
        {
            if (trialBalance.ContainsKey(current))
                yield return current;
            yield break;
        }

        foreach (var (legacy, resolution) in legacyOwners)
        {
            var sameAccount = LedgerAccounts.Securities(LedgerSecurityKey.Unresolved(legacy.Symbol!), key.FinancialAccountId) == legacy;
            if (!sameAccount)
                continue;

            // An ambiguous account that may hold part of this security's carrying value cannot be
            // split or dropped: either would value the holding on a partial balance, so fail closed.
            if (resolution.Status == CanonicalSecurityResolutionStatus.Ambiguous
                && resolution.Candidates.Contains(securityId)
                && trialBalance.GetValueOrDefault(legacy) != 0m)
            {
                throw new InvalidOperationException(
                    $"Legacy ticker-keyed account '{legacy}' may belong to security '{securityId:D}' but its ticker named " +
                    $"{resolution.Candidates.Count} securities while it was posted ({string.Join(", ", resolution.Candidates.Select(static id => id.ToString("D")))}); " +
                    "reclass it to SecurityId-keyed accounts before valuing this holding.");
            }

            var owned = resolution.IsResolved
                ? resolution.SecurityId == securityId
                : legacy == current && resolution.Status != CanonicalSecurityResolutionStatus.Ambiguous;
            if (owned)
                yield return legacy;
        }
    }

    private async Task<IReadOnlyDictionary<LedgerAccount, CanonicalSecurityResolution>?> ResolveLegacyOwnersAsync(
        Guid ledgerBookId,
        IReadOnlyDictionary<LedgerAccount, decimal> trialBalance,
        DateTimeOffset asOfUtc,
        LedgerLineDimensionSet? dimensions,
        IReadOnlySet<LedgerAccount> unscopedAccounts,
        CancellationToken ct)
    {
        if (resolver is null)
            return null;

        var legacyAccounts = LedgerSecurityKeyMigration.FindLegacyAccounts(trialBalance.Keys)
            .Where(static account => account.Name == LedgerAccounts.SecuritiesAccountName)
            .ToArray();
        var owners = new Dictionary<LedgerAccount, CanonicalSecurityResolution>();
        if (legacyAccounts.Length == 0)
            return owners;

        var windows = await LedgerLegacyPostingWindows.ReadAsync(
                store, ledgerBookId, legacyAccounts.Where(account => !unscopedAccounts.Contains(account)).ToArray(), asOfUtc, dimensions, ct)
            .ConfigureAwait(false);
        var unscopedWindows = await LedgerLegacyPostingWindows.ReadAsync(
                store, ledgerBookId, legacyAccounts.Where(unscopedAccounts.Contains).ToArray(), asOfUtc, lineDimensions: null, ct)
            .ConfigureAwait(false);
        foreach (var legacy in legacyAccounts)
        {
            var window = unscopedAccounts.Contains(legacy)
                ? unscopedWindows.GetValueOrDefault(legacy)
                : windows.GetValueOrDefault(legacy);
            owners[legacy] = await LedgerSecurityKeyMigration.ResolveLegacyTickerAsync(
                    resolver, legacy.Symbol!, window, asOfUtc, ct)
                .ConfigureAwait(false);
        }

        return owners;
    }
}
