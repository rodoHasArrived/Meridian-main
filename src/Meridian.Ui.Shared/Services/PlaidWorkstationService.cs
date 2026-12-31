using Meridian.Application.Integrations;
using System.Security.Cryptography;
using System.Text;
using Meridian.FinancialOperations.Banking;
using Meridian.Application.Config.Credentials;
using Meridian.DataIntegration.Credentials;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.FundAccounts;
using Meridian.Contracts.Banking;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Plaid;
using Meridian.Infrastructure.Adapters.Plaid;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Coordinates Plaid linking, institution search, item discovery, and account synchronization.
/// </summary>
public sealed partial class PlaidWorkstationService : IPlaidIngestionService, IPlaidPendingLinkService, IPlaidTransferService
{
    private const string ProviderId = "plaid";

    private readonly PlaidSyncScopeResolver? _scopes;
    private readonly IFinancialSyncStore? _syncStore;
    private readonly IPlaidClient _client;
    private readonly IPlaidConnectionRepository _repository;
    private readonly IProviderCredentialStore _credentialStore;
    private readonly IFundAccountService? _fundAccountService;
    private readonly IBankingService? _bankingService;
    private readonly PlaidOptions _options;
    private readonly ILogger<PlaidWorkstationService> _logger;

    public PlaidWorkstationService(
        IPlaidClient client,
        IPlaidConnectionRepository repository,
        IProviderCredentialStore credentialStore,
        PlaidOptions options,
        ILogger<PlaidWorkstationService> logger,
        IFundAccountService? fundAccountService = null,
        IBankingService? bankingService = null,
        PlaidSyncScopeResolver? scopes = null, IFinancialSyncStore? syncStore = null)
    {
        _scopes = scopes;
        _syncStore = syncStore;
        _client = client;
        _repository = repository;
        _credentialStore = credentialStore;
        _options = options;
        _logger = logger;
        _fundAccountService = fundAccountService;
        _bankingService = bankingService;
    }

    private PlaidProductDto[] LinkProducts(IReadOnlyList<PlaidProductDto>? requested, bool hasLinkTarget)
    {
        var products = (requested is { Count: > 0 }
            ? requested
            : _options.DefaultProducts ?? PlaidOptions.Default.DefaultProducts!).Distinct().ToArray();
        if (products is [PlaidProductDto.Investments] && (!hasLinkTarget || !_options.EnableInvestments))
            throw new InvalidOperationException("Holdings require an enabled investment link target.");
        if (products.Length > 1)
            products = products.Where(static product => product != PlaidProductDto.Investments).ToArray();
        // An empty selection would cause the HTTP client to request additional products.
        if (products.Length == 0 || products.Any(product => !Enum.IsDefined(product)))
            throw new InvalidOperationException("Select a supported bank product.");
        return products;
    }

    public async Task<PlaidLinkTokenResponse> CreateLinkTokenAsync(PlaidLinkTokenRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.UpdateItemId is { } updateItemId)
            return await CreateRenewalLinkTokenAsync(updateItemId, request, ct).ConfigureAwait(false);
        var (credentials, pending, _) = await ResolveLinkAsync(request.ConnectionId, request.MeridianAccountId, institutionSearch: false, ct).ConfigureAwait(false);
        var products = LinkProducts(request.Products, pending is not null);
        var webhookUrl = pending is null ? request.WebhookUrl ?? BuildWebhookUrl() : BuildWebhookUrl();
        var result = await _client.CreateLinkTokenAsync(
                credentials,
                request with
                {
                    Products = products,
                    WebhookUrl = webhookUrl
                },
                ct)
            .ConfigureAwait(false);
        return result with
        {
            InstitutionId = request.InstitutionId,
            InstitutionName = request.InstitutionName,
            Environment = credentials.Environment
        };
    }

    public async Task<PlaidInstitutionSearchResult> SearchInstitutionsAsync(
        string query,
        IReadOnlyList<PlaidProductDto>? products = null,
        IReadOnlyList<string>? countryCodes = null,
        string? connectionId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Trim().Length < 2)
        {
            return new PlaidInstitutionSearchResult(query ?? string.Empty, Array.Empty<PlaidInstitutionDto>(), RequestId: null);
        }

        var (credentials, pending, _) = await ResolveLinkAsync(connectionId, null, institutionSearch: true, ct).ConfigureAwait(false);
        var requestedProducts = LinkProducts(products, pending is not null);
        return await _client.SearchInstitutionsAsync(
                credentials,
                query.Trim(),
                requestedProducts,
                countryCodes is { Count: > 0 } ? countryCodes : ["US"],
                ct)
            .ConfigureAwait(false);
    }

    public async Task<PlaidPublicTokenExchangeResult> ExchangePublicTokenAsync(
        PlaidPublicTokenExchangeRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.PublicToken))
            throw new InvalidOperationException("A public token is required to link a bank.");
        if (request.Accounts is null || request.Accounts.Any(a => a is null || string.IsNullOrWhiteSpace(a.PlaidAccountId))
            || request.Accounts.Select(a => a.PlaidAccountId).Distinct(StringComparer.Ordinal).Count() != request.Accounts.Count)
            throw new InvalidOperationException("Plaid account bindings require unique, nonempty external account IDs.");
        var accountId = request.Accounts.FirstOrDefault()?.MeridianAccountId;
        var (credentials, pending, governed) = await ResolveLinkAsync(request.ConnectionId, accountId, institutionSearch: false, ct).ConfigureAwait(false);
        if (pending is not null && (request.Accounts.Count == 0 ||
            request.Accounts.Any(a => a.MeridianAccountId.HasValue || a.EntityId.HasValue)))
            throw PlaidSyncScopeResolver.Denied();
        if (governed is not null)
        {
            if (request.Accounts.Count != governed.Accounts.Count)
                throw PlaidSyncScopeResolver.Denied();
            request = request with
            {
                Accounts = request.Accounts.Select(link =>
                {
                    var trusted = governed.Accounts.SingleOrDefault(b => b.ExternalAccountId == link.PlaidAccountId);
                    if (trusted is null || (link.MeridianAccountId.HasValue && link.MeridianAccountId != trusted.AccountId) ||
                        (link.EntityId.HasValue && link.EntityId != trusted.EntityId))
                        throw PlaidSyncScopeResolver.Denied();
                    return link with { MeridianAccountId = trusted.AccountId, EntityId = trusted.EntityId };
                }).ToArray()
            };
        }
        var attemptId = Guid.Empty;
        // Once dispatched, finish the one-use exchange even if the browser disconnects.
        using var completion = pending is null ? null : new CancellationTokenSource(TimeSpan.FromMinutes(2));
        if (pending is not null)
        {
            ct.ThrowIfCancellationRequested();
            var target = pending.Target;
            attemptId = await _repository.BeginLinkAttemptAsync(target.TenantId, target.CompanyId, target.ConnectionId, ct)
                .ConfigureAwait(false);
            ct = completion!.Token;
        }
        var exchange = await _client.ExchangePublicTokenAsync(credentials, request.PublicToken, ct).ConfigureAwait(false);
        await using var lease = await _repository.AcquireItemSyncLeaseAsync(exchange.ItemId, ct).ConfigureAwait(false);
        var items = await _repository.ListItemsAsync(ct).ConfigureAwait(false);
        if (items.Any(item => item.ItemId != exchange.ItemId
            && string.Equals(item.ItemId, exchange.ItemId, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("A different Plaid item already owns this credential key.");
        var previous = items.FirstOrDefault(item => item.ItemId == exchange.ItemId);
        if (previous?.PendingExternalAccountId is not null || previous?.InvestmentBindingKey is not null ||
            (pending is not null && (previous is not null || _scopes!.Bindings.Any(b =>
                b.ItemId.Equals(exchange.ItemId, StringComparison.OrdinalIgnoreCase)))))
            throw PlaidSyncScopeResolver.Denied();
        if ((governed is not null && governed.Binding.ItemId != exchange.ItemId) ||
            (previous?.FinancialOwnerKey is not null && previous.FinancialOwnerKey != governed?.Binding.Scope.Key))
            throw PlaidSyncScopeResolver.Denied();
        if (previous is not null)
        {
            if (previous.Environment != credentials.Environment)
                throw new InvalidOperationException("Cannot relink an existing Plaid item in a different environment.");
            var requested = request.Accounts.ToDictionary(account => account.PlaidAccountId, StringComparer.Ordinal);
            var priorAccounts = await _repository.ListAccountsAsync(exchange.ItemId, ct).ConfigureAwait(false);
            foreach (var prior in priorAccounts.Where(account => account.MeridianAccountId.HasValue))
            {
                if (!requested.TryGetValue(prior.PlaidAccountId, out var linked)
                    || linked.MeridianAccountId != prior.MeridianAccountId || linked.EntityId != prior.EntityId)
                    throw new InvalidOperationException("Relinking cannot remove or redirect a bound Plaid account.");
            }
        }
        var accessTokenKey = FilePlaidConnectionRepository.BuildAccessTokenKey(exchange.ItemId);
        if (governed is not null)
            await _scopes!.SaveTokenAsync(governed, accessTokenKey, exchange.AccessToken, ct).ConfigureAwait(false);
        else if (pending is null)
            await _credentialStore.SaveAsync(
                new ProviderCredentialSaveRequest(
                    ProviderId,
                    new Dictionary<string, string?>
                    {
                        [accessTokenKey] = exchange.AccessToken
                    },
                    Environment: credentials.Environment.ToString().ToLowerInvariant(),
                    Actor: request.RequestedBy,
                    Metadata: new Dictionary<string, string>
                    {
                        ["lastLinkedPlaidItemId"] = exchange.ItemId,
                        ["lastPlaidInstitutionId"] = request.InstitutionId ?? string.Empty
                    }),
                ct)
            .ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;
        var item = new PlaidItemDto(
            exchange.ItemId,
            request.InstitutionId ?? "unknown",
            request.InstitutionName ?? "Plaid institution",
            credentials.Environment,
            pending is null ? PlaidItemStatusDto.Linked : PlaidItemStatusDto.ExchangeIncomplete,
            accessTokenKey,
            TransactionsCursor: null,
            LinkedAt: now,
            LastSyncedAt: null,
            ConsentExpiresAt: null,
            LastWebhookType: null,
            LastWebhookCode: null,
            LastError: null)
        {
            FinancialOwnerKey = pending?.Target.OwnerKey(exchange.ItemId) ?? governed?.Binding.Scope.Key,
            PendingExternalAccountId = pending?.Target.ExternalAccountId
        };
        var accounts = request.Accounts.Select(account => new PlaidAccountDto(
            account.PlaidAccountId,
            exchange.ItemId,
            account.Name,
            account.OfficialName,
            MaskOnly(account.Mask),
            account.Type,
            account.Subtype,
            account.PersistentAccountId,
            account.MeridianAccountId,
            account.EntityId,
            VerificationStatus: null)).ToArray();
        if (pending is not null)
        {
            // Leave a visible, unusable item if vault rotation or the final metadata commit fails.
            await _repository.RetainExchangedItemAsync(attemptId, item, accounts, ct).ConfigureAwait(false);
            await _scopes!.SavePendingTokenAsync(pending, accessTokenKey, exchange.AccessToken, ct).ConfigureAwait(false);
            item = item with { Status = PlaidItemStatusDto.PendingMapping };
        }
        await _repository.UpsertItemAsync(item, accounts, ct).ConfigureAwait(false);
        return new PlaidPublicTokenExchangeResult(await _repository.GetItemAsync(item.ItemId, ct).ConfigureAwait(false) ?? item, accounts, exchange.RequestId);
    }

    public async Task<IReadOnlyList<PlaidItemDto>> ListItemsAsync(CancellationToken ct = default)
    {
        var items = await _repository.ListItemsAsync(ct).ConfigureAwait(false);
        if (_scopes?.Governed != true)
            return items.Where(item => item.FinancialOwnerKey is null).ToArray();
        var visible = new List<PlaidItemDto>();
        foreach (var item in items)
        {
            try
            {
                if (item.InvestmentBindingKey is not null)
                    continue;
                if (item.PendingExternalAccountId is not null)
                {
                    if (await _scopes.CanSeePendingAsync(item, ct).ConfigureAwait(false))
                        visible.Add(item);
                    continue;
                }
                var access = await _scopes.ResolveAsync(item.ItemId, false, ct).ConfigureAwait(false);
                if (item.Environment != access.Credentials.Environment ||
                    (item.FinancialOwnerKey is not null && item.FinancialOwnerKey != access.Binding.Scope.Key))
                    continue;
                var authority = new FinancialMonitorScope(access.Binding.Scope, access.Accounts);
                var health = _syncStore is null ? null : await _syncStore.HealthAsync(authority, ct).ConfigureAwait(false);
                var last = _syncStore is null ? null : (await _syncStore.ListAsync(authority, 0, 1, ct).ConfigureAwait(false)).FirstOrDefault();
                visible.Add(item with
                {
                    LastSyncedAt = health?.LastPublishedAt,
                    TransactionsSyncIncomplete = last?.Status != Meridian.Contracts.Integrations.FinancialSyncStatus.Completed ||
                        last.ReceiptId is null || health?.InProgress == true
                });
            }
            catch (UnauthorizedAccessException) { /* An inaccessible item is absent from discovery. */ }
        }
        return visible;
    }

    internal Task<ProfileBankLinkDto?> ReadProfileBankLinkAsync(AccountSummaryDto account,
        AccountBalanceSnapshotDto? balance, DateTimeOffset now, CancellationToken ct) =>
        _scopes?.ReadProfileBankLinkAsync(account, _repository, balance, now, ct) ?? Task.FromResult<ProfileBankLinkDto?>(null);

    public async Task<IReadOnlyList<PlaidAccountDto>> ListAccountsAsync(string? itemId = null, CancellationToken ct = default)
    {
        var visible = (await ListItemsAsync(ct).ConfigureAwait(false)).ToDictionary(i => i.ItemId, StringComparer.Ordinal);
        var accounts = await _repository.ListAccountsAsync(itemId, ct).ConfigureAwait(false);
        return accounts.Where(account =>
        {
            if (!visible.TryGetValue(account.ItemId, out var item))
                return false;
            if (item.PendingExternalAccountId is not null)
                return !account.MeridianAccountId.HasValue && !account.EntityId.HasValue;
            return _scopes?.Governed != true ||
                (_scopes.RequireBinding(account.ItemId).Accounts.TryGetValue(account.PlaidAccountId, out var id)
                 && id == account.MeridianAccountId);
        }).ToArray();
    }

    public async Task<PlaidSyncResult> SyncItemAsync(PlaidSyncRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_scopes?.Governed == true)
            return await SyncGovernedAsync(request, false, null, ct).ConfigureAwait(false);
        await using var lease = await _repository.AcquireItemSyncLeaseAsync(request.ItemId, ct).ConfigureAwait(false);
        try
        {
            return await SyncLinkedItemAsync(request, ct).ConfigureAwait(false);
        }
        catch (PlaidProviderException ex) when (ex.ItemAccessLost)
        {
            await RecordAccessLostAsync(request.ItemId).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<PlaidSyncResult> SyncLinkedItemAsync(PlaidSyncRequest request, CancellationToken ct)
    {
        var item = await _repository.GetItemAsync(request.ItemId, ct).ConfigureAwait(false)
                   ?? throw new InvalidOperationException($"Plaid item '{request.ItemId}' is not linked.");
        if (!string.Equals(item.ItemId, request.ItemId, StringComparison.Ordinal))
            throw new InvalidOperationException("Plaid item identity does not match the requested scope.");
        if (_scopes?.Governed == true || item.FinancialOwnerKey is not null)
            throw new InvalidOperationException("Governed synchronization requires durable financial storage.");
        if (request.SyncTransactions)
            await _repository.BeginTransactionSyncAsync(item.ItemId, item.TransactionsCursor, ct).ConfigureAwait(false);
        var credentials = await ResolveCredentialsAsync(ct).ConfigureAwait(false);
        if (item.Status != PlaidItemStatusDto.Linked || item.Environment != credentials.Environment
            || item.ConsentExpiresAt <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException("Plaid account access requires a linked item with current consent in the credential environment.");
        var accessToken = await ResolveAccessTokenAsync(item, ct).ConfigureAwait(false);
        var accounts = await _repository.ListAccountsAsync(item.ItemId, ct).ConfigureAwait(false);
        var warnings = new List<string>();
        IReadOnlyList<PlaidBalanceOutcomeDto> balanceOutcomes = [];
        var bankLineCount = 0;
        var investmentHoldingCount = 0;
        var investmentTransactionCount = 0;
        var identityCount = 0;

        if (request.SyncBalances)
        {
            var balances = await _client.GetBalancesForItemAsync(credentials, accessToken, item.ItemId, ct).ConfigureAwait(false);
            balanceOutcomes = await RecordBalancesAsync(item, accounts, balances, request.RequestedBy, warnings, ct)
                .ConfigureAwait(false);
        }

        if (request.SyncTransactions)
        {
            bankLineCount = await SyncTransactionWindowAsync(item, accounts, credentials, accessToken, request.RequestedBy, ct)
                .ConfigureAwait(false);
        }

        if (request.SyncInvestments)
            warnings.Add("Use a separately approved investment review to read holdings.");

        if (request.SyncIdentity)
        {
            var identities = await _client.GetIdentityAsync(credentials, accessToken, ct).ConfigureAwait(false);
            identityCount = await UpdateIdentityStatusAsync(item, accounts, identities, ct).ConfigureAwait(false);
        }

        var syncedAt = DateTimeOffset.UtcNow;
        var balanceCount = balanceOutcomes.Count(outcome => outcome.Status == PlaidBalanceOutcomeStatusDto.Recorded);
        if (!request.SyncTransactions && (balanceCount > 0 || request.SyncIdentity))
            await _repository.TouchLastSyncAsync(item.ItemId, syncedAt, ct).ConfigureAwait(false);
        _logger.LogInformation(
            "Plaid item {ItemId} synced with {BalanceCount} balance snapshots and {BankLineCount} bank lines",
            item.ItemId,
            balanceCount,
            bankLineCount);
        return new PlaidSyncResult(
            item.ItemId,
            balanceCount,
            bankLineCount,
            investmentHoldingCount,
            investmentTransactionCount,
            identityCount,
            syncedAt,
            warnings)
        {
            BalanceOutcomes = balanceOutcomes
        };
    }

    public async Task<PlaidWebhookEventDto> RecordWebhookAsync(PlaidWebhookEventDto webhook, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(webhook);
        // Plaid's transfer notification names no item and no transfer. It is retained in both modes,
        // so every open transfer shows that it needs another read, and it never touches an item.
        if (webhook.WebhookType == "TRANSFER")
        {
            var retained = await _repository.TryAppendTransferWebhookAsync(webhook, ct).ConfigureAwait(false);
            return webhook with { Duplicate = !retained };
        }
        if (_scopes?.Governed == true)
        {
            if (webhook.WebhookType == "TRANSACTIONS")
            {
                var binding = _scopes.RequireBinding(webhook.ItemId);
                if (_syncStore is null)
                    throw new InvalidOperationException("Durable synchronization storage is unavailable.");
                var retainedItem = await _repository.GetItemAsync(binding.ItemId, ct).ConfigureAwait(false);
                if (retainedItem?.PendingExternalAccountId is not null || retainedItem?.InvestmentBindingKey is not null)
                    throw PlaidSyncScopeResolver.Denied();
                var queued = await _syncStore.EnqueueVerifiedWebhookAsync(binding.Scope, webhook.EventId, ct).ConfigureAwait(false);
                return webhook with { Duplicate = !queued };
            }
            // Only loss of access can change a guarded item here. Reconnecting requires a trusted exchange or a renewal Plaid confirms.
            if (webhook.WebhookType != "ITEM" || webhook.WebhookCode is not ("PENDING_EXPIRATION" or "USER_PERMISSION_REVOKED"
                or "USER_ACCOUNT_REVOKED" or "ERROR" or "PENDING_DISCONNECT"))
            {
                _ = _scopes.RequireBinding(webhook.ItemId);
                return webhook;
            }
            await using var lease = await _repository.AcquireItemSyncLeaseAsync(webhook.ItemId, ct).ConfigureAwait(false);
            var item = await _repository.GetItemAsync(webhook.ItemId, ct).ConfigureAwait(false);
            if (item?.PendingExternalAccountId is null && item?.InvestmentBindingKey is null)
                _ = _scopes.RequireBinding(webhook.ItemId);
            if (item is null || !FilePlaidConnectionRepository.IsNewAccessLoss(item, webhook))
                return webhook with { Duplicate = true };
            await _repository.UpdateItemStatusAsync(item.ItemId, FilePlaidConnectionRepository.LossStatus(webhook.WebhookCode), webhook.WebhookType, webhook.WebhookCode, null, ct)
                .ConfigureAwait(false);
            return webhook;
        }
        var added = await _repository.TryAppendWebhookAsync(webhook, ct).ConfigureAwait(false);
        return webhook with { Duplicate = !added };
    }

    public async Task<PlaidTransferResult> CreateSandboxTransferAsync(
        PlaidTransferRequest request,
        PlaidTransferCaller? caller = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!_options.EnableTransfers)
        {
            return Blocked("Plaid transfer creation is disabled. Enable sandbox/development transfers explicitly before using this route.", request);
        }

        // Every environment guard is evaluated against the environment the request will actually be
        // sent to: the stored credential's environment. A configured default that disagrees with it is
        // refused rather than reconciled, because either one may be the mistake.
        var resolved = await ResolveTransferCredentialsAsync(ct).ConfigureAwait(false);
        if (resolved.Refusal is not null)
        {
            return Blocked(resolved.Refusal, request);
        }

        var credentials = resolved.Credentials!;
        var environment = credentials.Environment;
        if (!_options.AllowsTransferCreationFor(environment))
        {
            return Blocked(
                environment == PlaidEnvironmentDto.Production
                    ? "Plaid live transfers are blocked until live-transfer readiness is explicitly enabled."
                    : "Plaid transfer creation is disabled. Enable sandbox/development transfers explicitly before using this route.",
                request,
                environment);
        }

        if (_bankingService is null)
        {
            return Blocked("Banking service is not registered; Meridian payment approval cannot be verified.", request, environment);
        }

        var payment = await _bankingService.GetPaymentAsync(request.PendingPaymentId, ct).ConfigureAwait(false);
        if (payment is null || IsBoundElsewhere(payment, caller))
        {
            // One answer for both, so the caller cannot learn that another tenant's payment exists.
            throw new KeyNotFoundException("The payment was not found.");
        }

        // A company's payment without a ledger book was never checked against the book of record, so
        // sending it could pay again what a shadow book's incumbent system already pays.
        if (!PaymentCompanyScope.IsUnattributed(payment) && payment.LedgerBookId is null)
        {
            return Blocked(
                "This payment names no ledger book, so it cannot be sent as a bank transfer. " +
                "Initiate a new payment with a ledger book, have it approved, and request the transfer for that payment.",
                request,
                environment);
        }

        if (payment.EntityId != request.EntityId)
        {
            return Blocked("Approved Meridian payment evidence does not belong to the requested entity.", request, environment);
        }

        if (payment.Status != PaymentApprovalStatus.Approved)
        {
            return Blocked("Plaid transfer authorization requires an approved Meridian payment.", request, environment);
        }

        if (payment.Amount != request.Amount)
        {
            return Blocked("Plaid transfer authorization amount must match the approved Meridian payment.", request, environment);
        }

        // Plaid is sent two decimals. A payment retained before initiation refused finer amounts would
        // move a different amount than was approved.
        if (decimal.Round(payment.Amount, 2) != payment.Amount)
        {
            return Blocked(
                "The approved Meridian payment amount has more than two decimal places and cannot be sent exactly. " +
                "Initiate a new payment in whole cents, have it approved, and request the transfer for that payment.",
                request,
                environment);
        }

        if (!TryNormalizeCurrency(payment.Currency, out var paymentCurrency))
        {
            return Blocked(
                "Approved Meridian payment currency is unresolved; remediate the legacy payment intent before transfer authorization.",
                request,
                environment);
        }

        if (!TryNormalizeCurrency(request.Currency, out var requestedCurrency) ||
            !string.Equals(requestedCurrency, paymentCurrency, StringComparison.Ordinal))
        {
            return Blocked("Plaid transfer authorization currency must match the approved Meridian payment.", request, environment);
        }

        if (!string.Equals(requestedCurrency, "USD", StringComparison.Ordinal))
        {
            return Blocked("Plaid transfer authorization is currently limited to USD.", request, environment);
        }

        if (TransferTermsRefusal(payment, request) is { } termsRefusal)
        {
            return Blocked(termsRefusal, request, environment);
        }

        var item = await _repository.GetItemAsync(request.ItemId, ct).ConfigureAwait(false);
        if (item is null)
        {
            return Blocked($"Plaid item '{request.ItemId}' is not linked.", request, environment);
        }

        if (item.Environment != environment)
        {
            return Blocked(
                $"Plaid item '{item.ItemId}' was linked in {item.Environment} but the stored credential targets {environment}; refusing the transfer.",
                request,
                environment);
        }

        if (item.PendingExternalAccountId is not null || item.InvestmentBindingKey is not null || item.Status != PlaidItemStatusDto.Linked)
        {
            return Blocked($"Plaid item '{item.ItemId}' is {item.Status}; repair the link before requesting a transfer.", request, environment);
        }

        var accounts = await _repository.ListAccountsAsync(item.ItemId, ct).ConfigureAwait(false);
        var account = accounts.FirstOrDefault(candidate =>
            string.Equals(candidate.PlaidAccountId, request.PlaidAccountId, StringComparison.Ordinal));
        if (account is null)
        {
            return Blocked("The requested Plaid account does not belong to the requested Plaid item.", request, environment);
        }

        if (account.EntityId != request.EntityId)
        {
            return Blocked("The requested Plaid account is not bound to the payment's entity.", request, environment);
        }

        if (string.IsNullOrWhiteSpace(account.OwnerName))
        {
            return Blocked(
                "The account holder's legal name is unknown. Run Plaid identity sync for this item before requesting a transfer.",
                request,
                environment);
        }

        // Refuse a second transfer for a payment that has already reached Plaid. This check runs before
        // authorization; TryBeginTransferAsync repeats it atomically before /transfer/create.
        var prior = await _repository.GetTransfersForPaymentAsync(request.PendingPaymentId, ct).ConfigureAwait(false);
        if (FilePlaidConnectionRepository.BlocksFurtherTransfers(prior))
        {
            return Blocked(DuplicateTransferMessage, request, environment);
        }

        var accessToken = await ResolveAccessTokenAsync(item, ct).ConfigureAwait(false);
        var idempotencyKey = BuildTransferIdempotencyKey(request.PendingPaymentId);
        var context = new PlaidTransferAuthorizationContext(account.OwnerName.Trim(), idempotencyKey);
        var authorization = await _client.AuthorizeTransferAsync(credentials, accessToken, request, context, ct).ConfigureAwait(false);
        if (!authorization.Approved)
        {
            var rejected = Record(
                PlaidTransferStatusDto.Rejected,
                authorization.DecisionRationale ?? "Plaid transfer authorization was rejected.",
                request,
                credentials,
                idempotencyKey,
                authorization.AuthorizationId);
            await _repository.RecordTransferAsync(rejected, ct).ConfigureAwait(false);
            return rejected;
        }

        if (string.IsNullOrWhiteSpace(authorization.AuthorizationId))
        {
            // The id is the only way to ask Plaid later whether the transfer exists, so never submit without it.
            return Blocked(
                "Plaid approved the transfer but returned no authorization id, so Meridian did not submit it. Nothing was sent.",
                request,
                environment);
        }

        var submitting = Record(
            PlaidTransferStatusDto.Authorized,
            "Plaid transfer authorized; submitting /transfer/create.",
            request,
            credentials,
            idempotencyKey,
            authorization.AuthorizationId);
        if (!await _repository.TryBeginTransferAsync(submitting, ct).ConfigureAwait(false))
        {
            return Blocked(DuplicateTransferMessage, request, environment);
        }

        (string TransferId, string Status) transfer;
        try
        {
            transfer = await _client.CreateTransferAsync(credentials, accessToken, request, authorization.AuthorizationId, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The request may have reached Plaid. Never retry here: record the outcome as uncertain so
            // the payment stays blocked until an operator reconciles it against Plaid transfer events.
            _logger.LogError(
                ex,
                "Plaid /transfer/create outcome is uncertain for payment {PendingPaymentId} (authorization {AuthorizationId}); reconciliation required",
                request.PendingPaymentId,
                authorization.AuthorizationId);
            var uncertain = Record(
                PlaidTransferStatusDto.Uncertain,
                "Plaid transfer outcome is uncertain. Reconcile authorization " + authorization.AuthorizationId +
                " against Plaid transfer events before taking any further action; Meridian will not retry.",
                request,
                credentials,
                idempotencyKey,
                authorization.AuthorizationId);
            await _repository.RecordTransferAsync(uncertain, CancellationToken.None).ConfigureAwait(false);
            return uncertain;
        }

        var result = Record(
            PlaidTransferStatusDto.Created,
            $"Plaid {environment.ToString().ToLowerInvariant()} transfer created with status '{transfer.Status}'.",
            request,
            credentials,
            idempotencyKey,
            authorization.AuthorizationId,
            transfer.TransferId) with
        {
            ProviderStatus = ParseProviderStatus(transfer.Status),
            ProviderStatusText = transfer.Status,
            ProviderStatusObservedAt = DateTimeOffset.UtcNow
        };
        await _repository.RecordTransferAsync(result, CancellationToken.None).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Derives the Plaid idempotency key for a Meridian payment. One payment maps to one key, so a
    /// repeated authorization request for the same payment cannot create a second authorization.
    /// </summary>
    public static string BuildTransferIdempotencyKey(Guid pendingPaymentId)
        => $"meridian-pay-{pendingPaymentId:N}";

    /// <summary>
    /// Why the requested direction and external account are not what was approved, or null when they
    /// match exactly. A payment approved without them is refused, never completed from the request.
    /// </summary>
    private static string? TransferTermsRefusal(PendingPaymentDto payment, PlaidTransferRequest request)
    {
        var approvedDirection = payment.Direction switch
        {
            PaymentDirection.Debit => "debit",
            PaymentDirection.Credit => "credit",
            _ => null
        };
        if (approvedDirection is null || string.IsNullOrWhiteSpace(payment.ExternalBankAccountId))
        {
            return "The approved Meridian payment does not state a direction and an external bank account, so its approval " +
                   "does not cover this transfer. Initiate a new payment that states both, have it approved, and request the transfer for that payment.";
        }

        if (!string.Equals(request.Direction, approvedDirection, StringComparison.Ordinal))
        {
            return $"Plaid transfer direction must match the approved Meridian payment, which was approved as '{approvedDirection}'.";
        }

        return string.Equals(request.PlaidAccountId, payment.ExternalBankAccountId, StringComparison.Ordinal)
            ? null
            : "Plaid transfer account must be the external bank account named on the approved Meridian payment.";
    }

    private const string DuplicateTransferMessage =
        "A Plaid transfer has already been authorized, created, or left uncertain for this payment; reconcile it instead of submitting again.";

    private async Task<(PlaidClientCredentials? Credentials, string? Refusal)> ResolveTransferCredentialsAsync(CancellationToken ct)
    {
        var read = await _credentialStore.ReadForProviderAsync(ProviderId, ct).ConfigureAwait(false);
        var clientId = FirstNonBlank(read?.Get("ClientId"), _options.ClientId);
        var secret = FirstNonBlank(read?.Get("Secret"), _options.Secret);
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(secret))
        {
            return (null, "Plaid client credentials are missing. Configure ClientId and Secret for provider 'plaid'.");
        }

        var storedEnvironment = read?.Environment;
        if (string.IsNullOrWhiteSpace(storedEnvironment))
        {
            return (new PlaidClientCredentials(clientId, secret, _options.Environment), null);
        }

        if (!TryParseEnvironment(storedEnvironment, out var environment))
        {
            return (null, $"The stored Plaid credential environment '{storedEnvironment.Trim()}' is not recognised; refusing the transfer.");
        }

        if (environment != _options.Environment)
        {
            return (null,
                $"The stored Plaid credential targets {environment} but Plaid is configured for {_options.Environment}; " +
                "align the configuration and the credential before requesting a transfer.");
        }

        return (new PlaidClientCredentials(clientId, secret, environment), null);
    }

    private async Task<PlaidClientCredentials> ResolveCredentialsAsync(CancellationToken ct)
    {
        var read = await _credentialStore.ReadForProviderAsync(ProviderId, ct).ConfigureAwait(false);
        var clientId = FirstNonBlank(read?.Get("ClientId"), _options.ClientId);
        var secret = FirstNonBlank(read?.Get("Secret"), _options.Secret);
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(secret))
        {
            throw new InvalidOperationException("Plaid client credentials are missing. Configure ClientId and Secret for provider 'plaid'.");
        }

        var environment = ParseEnvironment(read?.Environment ?? _options.Environment.ToString());
        return new PlaidClientCredentials(clientId, secret, environment);
    }

    private async Task<string> ResolveAccessTokenAsync(PlaidItemDto item, CancellationToken ct)
    {
        var read = await _credentialStore.ReadForProviderAsync(ProviderId, ct).ConfigureAwait(false);
        var token = read?.Get(item.AccessTokenKey);
        return string.IsNullOrWhiteSpace(token)
            ? throw new InvalidOperationException($"Plaid access token for item '{item.ItemId}' is missing from the encrypted credential store.")
            : token;
    }

    private async Task<int> UpdateIdentityStatusAsync(
        PlaidItemDto item,
        IReadOnlyList<PlaidAccountDto> accounts,
        IReadOnlyList<PlaidIdentitySnapshot> identities,
        CancellationToken ct)
    {
        var identityLookup = identities.ToDictionary(static identity => identity.PlaidAccountId, StringComparer.Ordinal);
        var updated = accounts.Select(account =>
            identityLookup.TryGetValue(account.PlaidAccountId, out var identity)
                ? account with
                {
                    VerificationStatus = identity.VerificationStatus,
                    OwnerName = string.IsNullOrWhiteSpace(identity.OwnerName) ? account.OwnerName : identity.OwnerName.Trim()
                }
                : account).ToArray();
        await _repository.UpdateAccountsAsync(item.ItemId, updated, ct).ConfigureAwait(false);
        return identities.Count;
    }

    private string? BuildWebhookUrl()
    {
        if (string.IsNullOrWhiteSpace(_options.WebhookBaseUrl))
        {
            return null;
        }

        return $"{_options.WebhookBaseUrl.TrimEnd('/')}/api/plaid/webhook";
    }

    private static PlaidTransferResult Blocked(
        string message,
        PlaidTransferRequest request,
        PlaidEnvironmentDto? environment = null)
        => new(
            PlaidTransferStatusDto.Blocked,
            message,
            PlaidAccountId: request.PlaidAccountId,
            PendingPaymentId: request.PendingPaymentId,
            CreatedAt: DateTimeOffset.UtcNow,
            ItemId: request.ItemId,
            Environment: environment,
            Amount: request.Amount,
            Currency: request.Currency,
            Direction: request.Direction);

    private static PlaidTransferResult Record(
        PlaidTransferStatusDto status,
        string message,
        PlaidTransferRequest request,
        PlaidClientCredentials credentials,
        string idempotencyKey,
        string authorizationId,
        string? transferId = null)
        => new(
            status,
            message,
            authorizationId,
            transferId,
            request.PlaidAccountId,
            request.PendingPaymentId,
            DateTimeOffset.UtcNow,
            request.ItemId,
            credentials.Environment,
            idempotencyKey,
            request.Amount,
            request.Currency,
            request.Direction,
            ClientIdDigest: DigestClientId(credentials));

    private static string? MaskOnly(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim()[^Math.Min(value.Trim().Length, 4)..];

    private static string? FirstNonBlank(params string?[] values)
        => values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));

    private static bool TryNormalizeCurrency(string? value, out string normalized)
    {
        normalized = value?.Trim().ToUpperInvariant() ?? string.Empty;
        return normalized.Length == 3 &&
               normalized.All(static character => char.IsAsciiLetter(character));
    }

    private static bool TryParseEnvironment(string value, out PlaidEnvironmentDto environment)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "production":
                environment = PlaidEnvironmentDto.Production;
                return true;
            case "development":
                environment = PlaidEnvironmentDto.Development;
                return true;
            case "sandbox":
                environment = PlaidEnvironmentDto.Sandbox;
                return true;
            default:
                environment = default;
                return false;
        }
    }

    private static PlaidEnvironmentDto ParseEnvironment(string? value)
        => value?.Trim().ToLowerInvariant() switch
        {
            "production" => PlaidEnvironmentDto.Production,
            "development" => PlaidEnvironmentDto.Development,
            _ => PlaidEnvironmentDto.Sandbox
        };

    private static Guid DeterministicGuid(string value)
    {
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes(value));
        return new Guid(bytes);
    }
}
