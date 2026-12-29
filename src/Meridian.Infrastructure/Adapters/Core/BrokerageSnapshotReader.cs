using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.ReferenceData;
using Meridian.Execution.Sdk;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>
/// A single connection's account and holdings reads. No order, activity or transfer contracts.
/// A scoped login must reach its anchor account before it can show any other account.
/// </summary>
public abstract class BrokerageSnapshotReader : IBrokerageAccountCatalog, IBrokeragePortfolioSync, IBrokerageSyncEnvironment, IDisposable
{
    private readonly HttpClient _client;
    private readonly Uri _baseUri;
    private readonly TimeProvider _clock;
    private string? _token;
    private bool _disposed;

    private protected BrokerageSnapshotReader(HttpClient client, string baseUrl, string providerId, string name,
        string environment, string anchor, string? token, TimeProvider? clock)
    {
        _client = client;
        _baseUri = new Uri(baseUrl);
        _clock = clock ?? TimeProvider.System;
        ProviderId = providerId;
        ProviderDisplayName = name;
        SyncEnvironment = environment;
        Anchor = Identifier(anchor);
        if (providerId == "ibkr-web" ? token is not null : !ValidToken(token))
            throw new ArgumentException("A valid scoped access token is required.");
        _token = token;
    }

    public string ProviderId { get; }
    public string ProviderDisplayName { get; }
    public string SyncEnvironment { get; }
    /// <summary>Hosted readers recheck the connection and credential generation around each provider request.</summary>
    public Func<string?, CancellationToken, Task>? ConfirmAccessAsync { private get; init; }

    private protected string Anchor { get; }
    private protected DateTimeOffset Now => _clock.GetUtcNow();

    public static bool ValidToken(string? token) => token is { Length: > 0 and <= 16384 }
        && token.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '+' or '/' or '=');

    public async Task<IReadOnlyList<BrokerageExternalAccountDto>> GetAccountsAsync(CancellationToken ct = default)
    {
        var rows = await ReadAccountsAsync(ct).ConfigureAwait(false);
        if (rows.Select(static account => account.AccountId).Distinct(StringComparer.Ordinal).Count() != rows.Count
            || !rows.Any(account => account.AccountId == Anchor))
            throw new InvalidDataException("The connection does not unambiguously identify its original brokerage account.");
        return rows;
    }

    public async Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
    {
        Identifier(externalAccountId);
        var accounts = await GetAccountsAsync(ct).ConfigureAwait(false);
        var selected = accounts.SingleOrDefault(account => account.AccountId == externalAccountId)
            ?? throw new InvalidDataException("The account is not available through this connection.");
        return await ReadPortfolioAsync(selected, ct).ConfigureAwait(false);
    }

    private protected abstract Task<IReadOnlyList<BrokerageExternalAccountDto>> ReadAccountsAsync(CancellationToken ct);
    private protected abstract Task<BrokeragePortfolioSnapshotDto> ReadPortfolioAsync(BrokerageExternalAccountDto account, CancellationToken ct);

    private protected async Task<JsonDocument> ReadAsync(string path, CancellationToken ct, string? requestedAccount = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();
        if (ConfirmAccessAsync is { } before)
            await before(requestedAccount, ct).ConfigureAwait(false);
        var uri = new Uri(_baseUri, path);
        if (!_baseUri.IsBaseOf(uri) || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("An account read cannot leave its provider endpoint.");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (_token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentRange is not null)
                throw new HttpRequestException("Brokerage snapshot read failed.", null, response.StatusCode);
            var body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (ConfirmAccessAsync is { } after)
                await after(requestedAccount, ct).ConfigureAwait(false);
            return JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 32 });
        }
        catch (HttpRequestException ex)
        {
            // Never retain the broker's body, account URL or underlying exception text in a status.
            throw new HttpRequestException("Brokerage snapshot read failed.", null, ex.StatusCode);
        }
        catch (JsonException)
        {
            throw Invalid();
        }
    }

    private protected BrokerageExternalAccountDto Account(string id, string? currency, string? status = null,
        string? label = null, Dictionary<string, string>? metadata = null)
    {
        metadata ??= new(StringComparer.Ordinal);
        metadata["environment"] = SyncEnvironment;
        return new(ProviderId, Identifier(id), label ?? ProviderDisplayName, status ?? "Unknown",
            currency ?? string.Empty, Now, metadata);
    }

    private protected static BrokeragePortfolioSnapshotDto Snapshot(BrokerageExternalAccountDto account,
        decimal? cash, decimal? equity, decimal? power, IReadOnlyList<BrokeragePositionSnapshotDto> holdings, DateTimeOffset observed)
    {
        if (holdings.Select(static row => row.PositionId).Distinct(StringComparer.Ordinal).Count() != holdings.Count)
            throw Invalid();
        var gaps = BrokerageBalanceSnapshotDto.IdentifyGaps(cash, equity, power, account.Currency);
        var balance = new BrokerageBalanceSnapshotDto(cash ?? 0m, equity ?? 0m, power ?? 0m, account.Currency) { Gaps = gaps };
        var issues = new List<string>();
        if (gaps != BrokerageBalanceGaps.None)
            issues.Add("Some account balances were not reported.");
        if (holdings.Any(static row => row.Gaps != BrokeragePositionGaps.None))
            issues.Add("Some position amounts were not reported.");
        return new(account, balance, holdings, observed, IsComplete: issues.Count == 0, CompletenessIssues: issues)
        { ComparisonOnly = true };
    }

    private protected static BrokeragePositionSnapshotDto Position(string id, string symbol, string assetClass, string? currency,
        decimal quantity, decimal? cost, decimal? price, decimal? marketValue, decimal? pnl)
    {
        if (quantity == 0m || symbol.Length > 64 || (currency is null && (cost ?? price ?? marketValue ?? pnl) is not null))
            throw Invalid();
        var gaps = BrokeragePositionGaps.None;
        if (cost is null)
            gaps |= BrokeragePositionGaps.AverageEntryPrice;
        if (price is null)
            gaps |= BrokeragePositionGaps.MarketPrice;
        if (marketValue is null)
            gaps |= BrokeragePositionGaps.MarketValue;
        if (pnl is null)
            gaps |= BrokeragePositionGaps.UnrealizedPnl;
        return new(symbol, quantity, cost ?? 0m, price ?? 0m, marketValue ?? 0m, pnl ?? 0m, assetClass, PositionId: id, Currency: currency)
        {
            Gaps = gaps,
            ValuationBasis = (price ?? marketValue ?? pnl) is null
                ? BrokeragePositionValuationBasis.Unavailable : BrokeragePositionValuationBasis.ProviderReported
        };
    }

    private protected static InvalidDataException Invalid() =>
        new("The broker response is incomplete, inconsistent or contains an unsupported instrument. No holdings were replaced.");

    private protected static string Identifier(string id) =>
        id is { Length: > 0 and <= 128 } && id.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? id : throw Invalid();

    private protected static string Currency(string? value) =>
        ProviderCurrencyCodes.TryNormalizeMajorUnit(value, out var code, out _)
            && CurrencyCodeCatalog.IsRecognized(code) ? code! : throw Invalid();

    private protected static JsonElement Field(JsonElement row, string key)
    {
        if (row.ValueKind != JsonValueKind.Object)
            throw Invalid();
        return row.TryGetProperty(key, out var value) ? value : default;
    }

    private protected static JsonElement.ArrayEnumerator Items(JsonElement value)
        => value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : throw Invalid();

    private protected static string Text(JsonElement row, string key) => OptionalText(row, key) ?? throw Invalid();

    private protected static string? OptionalText(JsonElement row, string key)
    {
        var value = Field(row, key);
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 and <= 256 } text
            || text != text.Trim() || text.Any(char.IsControl))
            throw Invalid();
        return text;
    }

    private protected static decimal? Amount(JsonElement row, string key)
    {
        var value = Field(row, key);
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        // Broker strings are plain decimals. Reject grouping, trailing signs and whitespace.
        // A rounded decimal (including underflow to zero) is not a provider observation.
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()!.AsSpan();
            if (!text.IsEmpty && text[0] is '-' or '+')
                text = text[1..];
            if (text.IsEmpty || text.IndexOfAnyExcept("0123456789.") >= 0)
                throw Invalid();
        }
        return SecurityScheduleDecimal.TryRead(value, out var result) ? result : throw Invalid();
    }

    public void Dispose()
    {
        _disposed = true;
        _token = null;
        _client.Dispose();
        GC.SuppressFinalize(this);
    }
}
