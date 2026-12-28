using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.AccountingSystem;
using Meridian.DataIntegration.Credentials;
using Meridian.ProviderSdk.AccountingSystem;

namespace Meridian.DataIntegration.AccountingSystem.QuickBooks;

/// <summary>Imports read-only QuickBooks Online accounting evidence and exposes connection verification and metadata.</summary>
public sealed class QuickBooksOnlineAccountingProvider :
    IAccountingSystemProvider,
    IAccountingSystemConnectionMetadataProvider,
    IAccountingSystemConnectionVerifier,
    IConnectionBoundAccountingProvider
{
    public const string Id = "quickbooks";

    private readonly IQuickBooksOnlineConnectionStore _connectionStore;
    private readonly IQuickBooksOnlineClient _client;
    private readonly SemaphoreSlim _connectionGate;

    public QuickBooksOnlineAccountingProvider(
        IQuickBooksOnlineConnectionStore connectionStore,
        IQuickBooksOnlineClient client)
        : this(connectionStore, client, new SemaphoreSlim(1, 1))
    {
    }

    private QuickBooksOnlineAccountingProvider(
        IQuickBooksOnlineConnectionStore connectionStore,
        IQuickBooksOnlineClient client,
        SemaphoreSlim connectionGate)
    {
        _connectionStore = connectionStore ?? throw new ArgumentNullException(nameof(connectionStore));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _connectionGate = connectionGate;
    }

    public string ProviderId => Id;

    public IAccountingSystemConnectionVerifier BindCredentials(IProviderCredentialStore credentialStore)
        => new QuickBooksOnlineAccountingProvider(new QuickBooksOnlineProviderCredentialConnectionStore(credentialStore), _client, _connectionGate);

    public string DisplayName => "QuickBooks Online";

    public AccountingSystemProviderCapabilities Capabilities { get; } = new(
        SupportsChartOfAccounts: true,
        SupportsJournalEntries: true,
        SupportsTrialBalance: true,
        SupportsPosting: false,
        EvidenceKinds:
        [
            "QuickBooksAccount",
            "QuickBooksJournalEntry",
            "QuickBooksTrialBalance",
            "QuickBooksGeneralLedger"
        ],
        RequiresCredentials: true)
    { JournalPopulationSource = "quickbooks:general-ledger:v1" };

    public Task<AccountingSystemConnectionMetadataDto> GetConnectionMetadataAsync(CancellationToken ct = default)
        => _connectionStore.GetMetadataAsync(ct);

    public async Task<AccountingSystemConnectionVerificationResult> VerifyConnectionAsync(CancellationToken ct = default)
    {
        await _connectionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        { return await VerifyConnectionCoreAsync(ct).ConfigureAwait(false); }
        finally { _connectionGate.Release(); }
    }

    private async Task<AccountingSystemConnectionVerificationResult> VerifyConnectionCoreAsync(CancellationToken ct)
    {
        var connection = await RequireConnectionAsync(ct).ConfigureAwait(false);
        var generation = connection.CredentialSnapshot?.CredentialGeneration;

        try
        {
            var token = await _client.RefreshAccessTokenAsync(connection, ct).ConfigureAwait(false);
            // A remote rotation must survive caller cancellation, and cannot replace newer operator credentials.
            generation = await _connectionStore.SaveRefreshTokenAsync(token.RefreshToken, connection, CancellationToken.None).ConfigureAwait(false);
            await _client.VerifyCompanyAsync(connection, token.AccessToken, ct).ConfigureAwait(false);
            var verifiedAt = DateTimeOffset.UtcNow;
            // The lifecycle records this result once, with the authenticated requesting actor.
            return new AccountingSystemConnectionVerificationResult(
                Success: true,
                ExternalCompanyId: connection.RealmId,
                LastError: null,
                VerifiedAtUtc: verifiedAt,
                Warnings: BuildReadOnlyWarnings(connection, token.Warnings))
            { ExpectedCredentialGeneration = generation };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var verifiedAt = DateTimeOffset.UtcNow;
            const string message = "QuickBooks Online verification failed. Check credentials, selected company realm, permissions and availability.";

            return new AccountingSystemConnectionVerificationResult(
                Success: false,
                ExternalCompanyId: null,
                LastError: message,
                VerifiedAtUtc: verifiedAt,
                Warnings: ["QuickBooks Online remains unavailable until OAuth credentials and the selected company realm are repaired."])
            { ExpectedCredentialGeneration = generation };
        }
    }

    public async Task<AccountingSystemImportDetailDto> ImportAsync(
        AccountingSystemImportRequestDto request,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        request ??= new AccountingSystemImportRequestDto();
        await _connectionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        { return await ImportCoreAsync(request, ct).ConfigureAwait(false); }
        finally { _connectionGate.Release(); }
    }

    private async Task<AccountingSystemImportDetailDto> ImportCoreAsync(AccountingSystemImportRequestDto request, CancellationToken ct)
    {
        var connection = await RequireConnectionAsync(ct).ConfigureAwait(false);
        var generation = connection.CredentialSnapshot?.CredentialGeneration;

        try
        {
            var token = await _client.RefreshAccessTokenAsync(connection, ct).ConfigureAwait(false);
            // Persist the complete rotated connection even if the caller cancelled after exchange.
            // The expected snapshot prevents replacing a newer operator-owned generation.
            generation = await _connectionStore.SaveRefreshTokenAsync(token.RefreshToken, connection, CancellationToken.None).ConfigureAwait(false);

            var evidence = await _client.ReadCompanyEvidenceAsync(connection, token.AccessToken, request, ct)
                .ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            await _connectionStore.RecordConnectionAsync(
                success: true,
                externalCompanyId: connection.RealmId,
                error: null,
                expectedCredentialGeneration: generation,
                occurredAtUtc: now,
                ct).ConfigureAwait(false);

            var periodStart = request.PeriodStart ?? DateOnly.FromDateTime(DateTime.UtcNow.Date.AddDays(-30));
            var periodEnd = request.PeriodEnd ?? DateOnly.FromDateTime(DateTime.UtcNow.Date);
            var fundProfileId = string.IsNullOrWhiteSpace(request.FundProfileId)
                ? "default-fund"
                : request.FundProfileId.Trim();
            var importId = $"qbo-{SanitizeId(connection.RealmId)}-{periodEnd:yyyyMMdd}";
            var displayName = string.IsNullOrWhiteSpace(connection.CompanyName)
                ? DisplayName
                : $"{DisplayName} - {connection.CompanyName}";

            var summary = new AccountingSystemImportSummaryDto(
                importId,
                ProviderId,
                displayName,
                fundProfileId,
                request.LedgerBookId,
                request.PersistPreview ? AccountingSystemImportStateDto.Imported : AccountingSystemImportStateDto.Previewed,
                periodStart,
                periodEnd,
                now,
                evidence.ChartAccounts.Count,
                evidence.JournalEntries.Count,
                evidence.TrialBalance.Count,
                evidence.EvidenceReferences,
                BuildReadOnlyWarnings(connection, token.Warnings.Concat(evidence.Warnings)))
            {
                ReviewWarnings = [.. token.Warnings, .. evidence.Warnings],
                JournalCoverage = evidence.JournalCoverage
            };

            return new AccountingSystemImportDetailDto(
                summary,
                evidence.ChartAccounts,
                evidence.JournalEntries,
                evidence.TrialBalance);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var occurredAt = DateTimeOffset.UtcNow;
            const string message = "QuickBooks Online read-only import failed. Check credentials, selected company realm, permissions and availability.";
            try
            {
                await _connectionStore.RecordConnectionAsync(
                    success: false,
                    externalCompanyId: connection.RealmId,
                    error: message,
                    expectedCredentialGeneration: generation,
                    occurredAtUtc: occurredAt,
                    ct).ConfigureAwait(false);
            }
            catch (ProviderCredentialConflictException)
            {
                // A stale import cannot invalidate the operator's replacement connection.
            }
            throw new InvalidOperationException(message);
        }
    }

    private async Task<QuickBooksOnlineConnection> RequireConnectionAsync(CancellationToken ct)
    {
        var connection = await _connectionStore.ReadAsync(ct).ConfigureAwait(false);
        if (connection is not null)
        {
            return connection;
        }

        var metadata = await _connectionStore.GetMetadataAsync(ct).ConfigureAwait(false);
        var missing = metadata.MissingFields.Count == 0
            ? "local QuickBooks OAuth credentials"
            : string.Join(", ", metadata.MissingFields);
        throw new InvalidOperationException($"QuickBooks Online local config is incomplete. Missing: {missing}.");
    }

    private static IReadOnlyList<string> BuildReadOnlyWarnings(
        QuickBooksOnlineConnection connection,
        IEnumerable<string> warnings)
    {
        var rows = new List<string>
        {
            "QuickBooks Online import is read-only; Meridian does not post, update, or export ledger entries through this adapter.",
            "Meridian remains the source of all ledger truth; external GL rows are retained as evidence and reconciliation inputs."
        };

        if (string.Equals(connection.Environment, "production", StringComparison.OrdinalIgnoreCase))
        {
            rows.Add("Production QuickBooks Online company selected. Mutating accounting actions remain disabled.");
        }

        rows.AddRange(warnings.Where(static warning => !string.IsNullOrWhiteSpace(warning)).Select(static warning => warning.Trim()));
        return rows.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string SanitizeId(string value)
        => string.Concat(value.Select(static ch => char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : '-')).Trim('-');
}

/// <summary>Reads QuickBooks connection credentials and metadata and persists rotated refresh tokens.</summary>
public interface IQuickBooksOnlineConnectionStore
{
    Task<QuickBooksOnlineConnection?> ReadAsync(CancellationToken ct = default);

    Task<AccountingSystemConnectionMetadataDto> GetMetadataAsync(CancellationToken ct = default);

    Task SaveRefreshTokenAsync(string refreshToken, CancellationToken ct = default);

    Task<string> SaveRefreshTokenAsync(string? refreshToken, QuickBooksOnlineConnection expectedConnection, CancellationToken ct = default)
        => throw new NotSupportedException("This QuickBooks connection store cannot conditionally retain rotated credentials.");

    Task RecordConnectionAsync(
        bool success,
        string? externalCompanyId,
        string? error,
        DateTimeOffset? occurredAtUtc = null,
        CancellationToken ct = default);

    Task RecordConnectionAsync(
        bool success,
        string? externalCompanyId,
        string? error,
        string? expectedCredentialGeneration,
        DateTimeOffset? occurredAtUtc = null,
        CancellationToken ct = default)
        => throw new NotSupportedException("This QuickBooks connection store cannot conditionally record verification.");
}

public sealed record QuickBooksOnlineConnection(
    string ClientId,
    string ClientSecret,
    string RefreshToken,
    string RealmId,
    string Environment,
    string? CompanyName)
{
    public ProviderCredentialReadResult? CredentialSnapshot { get; init; }
}

/// <summary>Exchanges QuickBooks OAuth tokens and retrieves accounting evidence through the provider API.</summary>
public interface IQuickBooksOnlineClient
{
    Task VerifyCompanyAsync(QuickBooksOnlineConnection connection, string accessToken, CancellationToken ct = default)
        => throw new NotSupportedException("This QuickBooks client cannot verify the selected company.");

    Task<QuickBooksOnlineTokenExchangeResult> ExchangeAuthorizationCodeAsync(
        QuickBooksOnlineAuthorizationCodeRequest request,
        CancellationToken ct = default);

    Task<QuickBooksOnlineTokenExchangeResult> RefreshAccessTokenAsync(
        QuickBooksOnlineConnection connection,
        CancellationToken ct = default);

    Task<QuickBooksOnlineCompanyEvidence> ReadCompanyEvidenceAsync(
        QuickBooksOnlineConnection connection,
        string accessToken,
        AccountingSystemImportRequestDto request,
        CancellationToken ct = default);
}

public sealed record QuickBooksOnlineAuthorizationCodeRequest(
    string ClientId,
    string ClientSecret,
    string Code,
    string RedirectUri);

public sealed record QuickBooksOnlineTokenExchangeResult(
    string AccessToken,
    string? RefreshToken,
    DateTimeOffset ExpiresAtUtc,
    IReadOnlyList<string> Warnings);

public sealed record QuickBooksOnlineCompanyEvidence(
    IReadOnlyList<AccountingSystemChartAccountDto> ChartAccounts,
    IReadOnlyList<AccountingSystemJournalEntryDto> JournalEntries,
    IReadOnlyList<AccountingSystemTrialBalanceLineDto> TrialBalance,
    IReadOnlyList<string> EvidenceReferences,
    IReadOnlyList<string> Warnings)
{
    public AccountingSystemJournalCoverageDto? JournalCoverage { get; init; }
}

/// <summary>Implements QuickBooks OAuth and accounting API requests for sandbox and production environments.</summary>
public sealed partial class QuickBooksOnlineHttpClient : IQuickBooksOnlineClient
{
    private const string TokenEndpoint = "https://oauth.platform.intuit.com/oauth2/v1/tokens/bearer";
    private const string ProductionAccountingBaseUrl = "https://quickbooks.api.intuit.com";
    private const string SandboxAccountingBaseUrl = "https://sandbox-quickbooks.api.intuit.com";

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = true
    };

    private readonly HttpClient _httpClient;

    public QuickBooksOnlineHttpClient(HttpClient httpClient)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    public async Task VerifyCompanyAsync(QuickBooksOnlineConnection connection, string accessToken, CancellationToken ct = default)
    {
        var realm = Uri.EscapeDataString(connection.RealmId);
        using var document = await GetJsonAsync(new Uri($"{AccountingBaseUrl(connection)}/v3/company/{realm}/companyinfo/{realm}"), accessToken, ct).ConfigureAwait(false);
        // Authorization of this realm-specific read proves company access. CompanyInfo.Id is a
        // company-local entity ID (commonly "1"), not the OAuth realm ID in the request path.
        if (!TryGetProperty(document.RootElement, "CompanyInfo", out var company) ||
            string.IsNullOrWhiteSpace(ReadString(company, "Id")))
            throw new InvalidOperationException("QuickBooks did not return the selected company information.");
    }

    public async Task<QuickBooksOnlineTokenExchangeResult> RefreshAccessTokenAsync(
        QuickBooksOnlineConnection connection,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ct.ThrowIfCancellationRequested();

        return await SendTokenRequestAsync(
            connection.ClientId,
            connection.ClientSecret,
            [
                new KeyValuePair<string, string>("grant_type", "refresh_token"),
                new KeyValuePair<string, string>("refresh_token", connection.RefreshToken)
            ],
            ct).ConfigureAwait(false);
    }

    public async Task<QuickBooksOnlineTokenExchangeResult> ExchangeAuthorizationCodeAsync(
        QuickBooksOnlineAuthorizationCodeRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientSecret);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Code);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RedirectUri);
        ct.ThrowIfCancellationRequested();

        return await SendTokenRequestAsync(
            request.ClientId,
            request.ClientSecret,
            [
                new KeyValuePair<string, string>("grant_type", "authorization_code"),
                new KeyValuePair<string, string>("code", request.Code),
                new KeyValuePair<string, string>("redirect_uri", request.RedirectUri)
            ],
            ct).ConfigureAwait(false);
    }

    private async Task<QuickBooksOnlineTokenExchangeResult> SendTokenRequestAsync(
        string clientId,
        string clientSecret,
        IReadOnlyList<KeyValuePair<string, string>> fields,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint);
        var credentialBytes = Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(credentialBytes));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("x-include-refresh-token-hard-expires-in", "true");
        request.Content = new FormUrlEncodedContent(fields);

        using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"OAuth token exchange returned status {(int)response.StatusCode}.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, DocumentOptions, ct).ConfigureAwait(false);
        var accessToken = ReadString(document.RootElement, "access_token");
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new InvalidOperationException("OAuth token exchange response did not include an access token.");
        }

        var expiresIn = ReadInt(document.RootElement, "expires_in") ?? 3600;
        var warnings = new List<string>();
        var refreshToken = ReadString(document.RootElement, "refresh_token");
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            warnings.Add("QuickBooks token refresh response did not include a rotated refresh token; existing token was retained.");
        }

        return new QuickBooksOnlineTokenExchangeResult(
            accessToken.Trim(),
            string.IsNullOrWhiteSpace(refreshToken) ? null : refreshToken.Trim(),
            DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expiresIn)),
            warnings);
    }

    public async Task<QuickBooksOnlineCompanyEvidence> ReadCompanyEvidenceAsync(
        QuickBooksOnlineConnection connection,
        string accessToken,
        AccountingSystemImportRequestDto request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        request ??= new AccountingSystemImportRequestDto();

        var periodStart = request.PeriodStart ?? DateOnly.FromDateTime(DateTime.UtcNow.Date.AddDays(-30));
        var periodEnd = request.PeriodEnd ?? DateOnly.FromDateTime(DateTime.UtcNow.Date);
        var accounts = await ReadAccountsAsync(connection, accessToken, ct).ConfigureAwait(false);
        var accountLookup = accounts.ToDictionary(static row => row.ExternalAccountId, StringComparer.OrdinalIgnoreCase);
        var journalEntries = await ReadJournalEntriesAsync(connection, accessToken, accountLookup, periodStart, periodEnd, ct).ConfigureAwait(false);
        var (balances, currency) = await ReadTrialBalanceAsync(connection, accessToken, accountLookup, periodStart, periodEnd, ct).ConfigureAwait(false);
        var evidenceRefs = new List<string>
        {
            $"quickbooks:company:{connection.RealmId}:chart-of-accounts",
            $"quickbooks:company:{connection.RealmId}:journal",
            $"quickbooks:company:{connection.RealmId}:trial-balance"
        };
        if (currency is null)
            return new(accounts, journalEntries, balances, evidenceRefs,
                ["QuickBooks supplied no report header. This manual journal preview cannot establish ledger completeness, basis or reporting currency."]);

        var chart = accounts.Select(a => string.IsNullOrWhiteSpace(a.Currency) ? a with { Currency = currency } : a).ToArray();
        var allPostings = await ReadGeneralLedgerAsync(connection, accessToken, accountLookup, journalEntries, currency,
            periodStart, periodEnd, ct).ConfigureAwait(false);
        evidenceRefs.Add($"quickbooks:company:{connection.RealmId}:general-ledger:accrual:{periodStart:yyyy-MM-dd}:{periodEnd:yyyy-MM-dd}");
        return new QuickBooksOnlineCompanyEvidence(chart, allPostings, balances, evidenceRefs, [])
        {
            JournalCoverage = AccountingSystemJournalCoverageDto.FromRead("quickbooks:general-ledger:v1",
                periodStart, periodEnd, currency, allPostings)
        };
    }

    private async Task<IReadOnlyList<AccountingSystemChartAccountDto>> ReadAccountsAsync(
        QuickBooksOnlineConnection connection,
        string accessToken,
        CancellationToken ct)
    {
        var rows = new List<AccountingSystemChartAccountDto>();
        await foreach (var account in ReadQueryAsync(connection, accessToken, "Account", "", ct).ConfigureAwait(false))
        {
            var id = ReadString(account, "Id")!;
            var accountCode = FirstNonBlank(
                ReadString(account, "AcctNum"),
                ReadString(account, "FullyQualifiedName"),
                ReadString(account, "Name"),
                id);
            var displayName = FirstNonBlank(ReadString(account, "Name"), ReadString(account, "FullyQualifiedName"), accountCode);
            var accountType = FirstNonBlank(ReadString(account, "Classification"), ReadString(account, "AccountType"), "Unknown");
            var currency = ReadReferenceValue(account, "CurrencyRef") ?? string.Empty;
            var parentId = ReadReferenceValue(account, "ParentRef");

            rows.Add(new AccountingSystemChartAccountDto(
                id.Trim(),
                accountCode,
                displayName,
                accountType,
                currency,
                ReadBool(account, "Active") ?? true,
                ParentExternalAccountId: parentId,
                EvidenceRef: $"quickbooks:company:{connection.RealmId}:account:{id.Trim()}"));
        }

        return rows;
    }

    private async Task<IReadOnlyList<AccountingSystemJournalEntryDto>> ReadJournalEntriesAsync(
        QuickBooksOnlineConnection connection,
        string accessToken,
        IReadOnlyDictionary<string, AccountingSystemChartAccountDto> accountLookup,
        DateOnly periodStart,
        DateOnly periodEnd,
        CancellationToken ct)
    {
        var dates = FormattableString.Invariant(
            $" where TxnDate >= '{periodStart:yyyy-MM-dd}' and TxnDate <= '{periodEnd:yyyy-MM-dd}'");
        var rows = new List<AccountingSystemJournalEntryDto>();
        await foreach (var entry in ReadQueryAsync(connection, accessToken, "JournalEntry", dates, ct).ConfigureAwait(false))
        {
            var id = ReadString(entry, "Id")!;
            var accountingDate = ParseDateOnly(ReadString(entry, "TxnDate"))
                ?? throw new InvalidOperationException("A QuickBooks journal has no valid posting date.");
            if (accountingDate < periodStart || accountingDate > periodEnd)
                throw new InvalidOperationException("A QuickBooks journal is outside the selected accounting period.");
            var currency = ReadReferenceValue(entry, "CurrencyRef") ?? string.Empty;
            var lines = ReadJournalLines(connection, id.Trim(), entry, accountLookup, currency);
            if (lines.Count < 2 || lines.Select(l => l.ExternalLineId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != lines.Count)
                throw new InvalidOperationException("A QuickBooks journal has incomplete or duplicate lines.");

            var totalDebits = lines.Sum(static line => line.Debit);
            var totalCredits = lines.Sum(static line => line.Credit);
            rows.Add(new AccountingSystemJournalEntryDto(
                id.Trim(),
                accountingDate,
                FirstNonBlank(ReadString(entry, "PrivateNote"), ReadString(entry, "DocNumber"), $"QuickBooks journal entry {id.Trim()}"),
                currency,
                totalDebits,
                totalCredits,
                lines,
                EvidenceRef: $"quickbooks:company:{connection.RealmId}:journal:{id.Trim()}"));
        }

        return rows;
    }

    private static IReadOnlyList<AccountingSystemJournalLineDto> ReadJournalLines(
        QuickBooksOnlineConnection connection,
        string entryId,
        JsonElement entry,
        IReadOnlyDictionary<string, AccountingSystemChartAccountDto> accountLookup,
        string currency)
    {
        if (!TryGetProperty(entry, "Line", out var linesElement) || linesElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var lines = new List<AccountingSystemJournalLineDto>();
        foreach (var line in linesElement.EnumerateArray())
        {
            if (!TryGetProperty(line, "JournalEntryLineDetail", out var detail))
            {
                if (ReadString(line, "DetailType") == "DescriptionOnly")
                    continue;
                throw new InvalidOperationException("A QuickBooks journal contains an unsupported posting line.");
            }

            var lineId = FirstNonBlank(ReadString(line, "Id"), $"{entryId}-{lines.Count + 1}");
            var accountId = ReadReferenceValue(detail, "AccountRef") ?? string.Empty;
            var accountName = ReadReferenceName(detail, "AccountRef");
            accountLookup.TryGetValue(accountId, out var account);
            var accountCode = account?.AccountCode ?? FirstNonBlank(accountName, accountId, "Unknown");
            var postingType = ReadString(detail, "PostingType");
            var amount = ReadDecimal(line, "Amount") ?? throw new InvalidOperationException("Invalid QuickBooks journal amount.");
            if (amount <= 0 || string.IsNullOrWhiteSpace(accountId))
                throw new InvalidOperationException("A QuickBooks journal requires a positive amount and account.");
            var debit = string.Equals(postingType, "Debit", StringComparison.OrdinalIgnoreCase) ? amount : 0m;
            var credit = string.Equals(postingType, "Credit", StringComparison.OrdinalIgnoreCase) ? amount : 0m;
            if (debit == 0m && credit == 0m)
                throw new InvalidOperationException("QuickBooks journal side must be debit or credit.");

            lines.Add(new AccountingSystemJournalLineDto(
                lineId,
                accountId,
                accountCode,
                FirstNonBlank(ReadString(line, "Description"), account?.DisplayName, accountCode),
                debit,
                credit,
                currency,
                EvidenceRef: $"quickbooks:company:{connection.RealmId}:journal:{entryId}:line:{lineId}")
            {
                ProviderDimensions = ReadPostingDimensions(detail)
            });
        }

        return lines;
    }

    private async Task<(IReadOnlyList<AccountingSystemTrialBalanceLineDto> Balances, string? Currency)> ReadTrialBalanceAsync(
        QuickBooksOnlineConnection connection,
        string accessToken,
        IReadOnlyDictionary<string, AccountingSystemChartAccountDto> accountLookup,
        DateOnly periodStart,
        DateOnly periodEnd,
        CancellationToken ct)
    {
        using var document = await GetJsonAsync(
            BuildReportUri(connection, "TrialBalance", periodStart, periodEnd),
            accessToken,
            ct).ConfigureAwait(false);

        var report = document.RootElement;
        var currency = TryGetProperty(report, "Header", out _)
            ? RequireReportHeader(report, "TrialBalance", periodStart, periodEnd) : null;
        var columns = ReadReportColumns(report, currency is not null);
        var rows = new List<AccountingSystemTrialBalanceLineDto>();
        foreach (var row in ReportRows(report, columns, requireTotals: currency is not null))
        {
            var accountId = row.AccountId;
            if (!accountLookup.TryGetValue(accountId, out var account))
                throw new InvalidOperationException("The QuickBooks trial balance contains an unknown chart account.");
            rows.Add(new(accountId, account.AccountCode, account.DisplayName, account.AccountType, row.Debit,
                row.Credit, currency ?? account.Currency, periodEnd,
                EvidenceRef: $"quickbooks:company:{connection.RealmId}:trial-balance:{SanitizeEvidenceId(accountId)}"));
        }
        if (rows.Count == 0 || rows.DistinctBy(r => r.ExternalAccountId).Count() != rows.Count ||
            currency is not null && rows.Sum(r => r.Debit) != rows.Sum(r => r.Credit))
            throw new InvalidOperationException("The QuickBooks trial balance is empty, duplicated or out of balance.");
        return (rows, currency);
    }

    private async Task<JsonDocument> GetJsonAsync(Uri uri, string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"QuickBooks API GET {uri.AbsolutePath} returned status {(int)response.StatusCode}.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, DocumentOptions, ct).ConfigureAwait(false);
    }

    private static Uri BuildQueryUri(QuickBooksOnlineConnection connection, string query)
        => new($"{AccountingBaseUrl(connection)}/v3/company/{Uri.EscapeDataString(connection.RealmId)}/query?query={Uri.EscapeDataString(query)}");

    private static Uri BuildReportUri(
        QuickBooksOnlineConnection connection,
        string reportName,
        DateOnly periodStart,
        DateOnly periodEnd)
        => new(
            $"{AccountingBaseUrl(connection)}/v3/company/{Uri.EscapeDataString(connection.RealmId)}/reports/{reportName}?start_date={periodStart:yyyy-MM-dd}&end_date={periodEnd:yyyy-MM-dd}&accounting_method=Accrual" +
            (reportName == "GeneralLedger" ? "&columns=tx_date,txn_type,doc_num,memo,klass_name,dept_name,debt_amt,credit_amt" : ""));

    private static string AccountingBaseUrl(QuickBooksOnlineConnection connection)
        => string.Equals(connection.Environment, "production", StringComparison.OrdinalIgnoreCase)
            ? ProductionAccountingBaseUrl
            : SandboxAccountingBaseUrl;

    private static bool TryGetProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            value = default;
            return false;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? ReadString(JsonElement element, string propertyName)
    {
        if (!TryGetProperty(element, propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.ToString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static bool? ReadBool(JsonElement element, string propertyName)
    {
        if (!TryGetProperty(element, propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => null
        };
    }

    private static int? ReadInt(JsonElement element, string propertyName)
    {
        var raw = ReadString(element, propertyName);
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static decimal? ReadDecimal(JsonElement element, string propertyName)
        => ParseDecimal(ReadString(element, propertyName));

    private static decimal? ParseDecimal(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        // Both journal and report debit/credit cells are unsigned. Validate grouping explicitly.
        // Invariant decimal parsing alone accepts misplaced thousands separators and rounds excess precision.
        var value = raw.Trim();
        var parts = value.Split('.');
        if (parts.Length > 2 || parts.Length == 2 && (parts[1].Length == 0 || !parts[1].All(char.IsAsciiDigit)))
            return null;
        var groups = parts[0].Split(',');
        if (groups[0].Length == 0 || groups.Length > 1 && groups[0].Length > 3 ||
            groups.Skip(1).Any(g => g.Length != 3) || groups.Any(g => !g.All(char.IsAsciiDigit)))
            return null;
        var digits = string.Concat(groups).TrimStart('0');
        var fraction = parts.Length == 1 ? "" : parts[1].TrimEnd('0');
        var normalized = (digits.Length == 0 ? "0" : digits) + (fraction.Length == 0 ? "" : "." + fraction);
        return decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed) &&
            parsed.ToString(CultureInfo.InvariantCulture) == normalized ? parsed : null;
    }

    private static DateOnly? ParseDateOnly(string? raw)
        => DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : null;

    private static string? ReadReferenceValue(JsonElement element, string propertyName)
    {
        if (!TryGetProperty(element, propertyName, out var reference) || reference.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return FirstNonBlank(ReadString(reference, "value"), ReadString(reference, "Value"));
    }

    private static string? ReadReferenceName(JsonElement element, string propertyName)
    {
        if (!TryGetProperty(element, propertyName, out var reference) || reference.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return FirstNonBlank(ReadString(reference, "name"), ReadString(reference, "Name"));
    }

    private static string FirstNonBlank(params string?[] values)
        => values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? string.Empty;

    private static string SanitizeEvidenceId(string value)
        => string.Concat(value.Select(static ch => char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : '-')).Trim('-');
}
