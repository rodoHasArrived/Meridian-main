using System.Net;
using System.Text.Json;

namespace Meridian.Tools.FinancialConnectionCheck;

/// <summary>
/// Each read has a fixed sequence of destinations. The adapter cannot expand this to orders,
/// transfers, authentication, other accounts, retries or an extra page without an explicit change.
/// </summary>
internal sealed class VerificationTransport(VerificationTarget target, HttpMessageHandler inner)
    : DelegatingHandler(inner), IHttpClientFactory
{
    private const int MaximumBytes = 8 * 1024 * 1024;
    private int _sent;

    internal static SocketsHttpHandler NewHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ActivityHeadersPropagator = null,
        ConnectTimeout = TimeSpan.FromSeconds(10)
    };

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false)
    {
        MaxResponseContentBufferSize = MaximumBytes,
        Timeout = TimeSpan.FromSeconds(25)
    };

    internal bool Complete => _sent == (target.Provider switch
    {
        "snaptrade" or "ibkr-web" => 3,
        "plaid-investments" => 1,
        _ => 2
    });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var number = Interlocked.Increment(ref _sent);
        if (request.RequestUri is not { IsAbsoluteUri: true } uri || uri.Scheme != Uri.UriSchemeHttps
            || request.Headers.Host is not null || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0
            || !Permitted(request, uri, number))
            throw new InvalidOperationException("Unexpected request in a read-only verification.");

        var response = await base.SendAsync(request, ct).ConfigureAwait(false);
        try
        {
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.Contains("Content-Range"))
                throw new HttpRequestException("Account read refused.", null, response.StatusCode);

            // Also bound readers that ask HttpClient for ResponseHeadersRead.
            await response.Content.LoadIntoBufferAsync(MaximumBytes, ct).ConfigureAwait(false);
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false),
                new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 48 });
            var root = json.RootElement;
            RejectAmbiguousNames(root);
            if (target.IsPlaid && (Field(root, "error_code").ValueKind != JsonValueKind.Undefined
                || Field(Field(root, "item"), "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)))
                throw new InvalidDataException();
            if (target.Provider == "robinhood" && number == 2)
            {
                // The bridge binds to an older DTO where an omitted decimal becomes zero.
                foreach (var row in Field(root, "positions").EnumerateArray())
                    if (Field(row, "quantity").ValueKind is not (JsonValueKind.Number or JsonValueKind.String))
                        throw new InvalidDataException();
            }
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    // Web JSON binding is case-insensitive. A second spelling must never silently win.
    private static void RejectAmbiguousNames(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in value.EnumerateObject())
            {
                if (!names.Add(field.Name))
                    throw new InvalidDataException();
                RejectAmbiguousNames(field.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in value.EnumerateArray())
                RejectAmbiguousNames(child);
        }
    }

    private static JsonElement Field(JsonElement value, string name)
    {
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var field in value.EnumerateObject())
                if (string.Equals(field.Name, name, StringComparison.OrdinalIgnoreCase))
                    return field.Value;
        return default;
    }

    private bool Permitted(HttpRequestMessage request, Uri uri, int number)
    {
        if (target.IsPlaid)
        {
            if (request.Method != HttpMethod.Post || request.Content?.Headers.ContentType?.MediaType != "application/json")
                return false;
            var path = (target.Provider, number) switch
            {
                ("plaid-bank" or "plaid-transactions", 1) => "/accounts/get",
                ("plaid-bank", 2) => "/accounts/balance/get",
                ("plaid-transactions", 2) => "/transactions/sync",
                ("plaid-investments", 1) => "/investments/holdings/get",
                _ => null
            };
            return path is not null && uri.AbsoluteUri == $"https://{target.Environment}.plaid.com{path}";
        }

        if (request.Method != HttpMethod.Get || request.Content is not null)
            return false;
        var account = target.Account;
        return (target.Provider, number) switch
        {
            ("alpaca", 1 or 2) => uri.AbsoluteUri ==
                (target.Environment == "paper" ? "https://paper-api.alpaca.markets" : "https://api.alpaca.markets")
                + (number == 1 ? "/v2/account" : "/v2/positions"),
            ("snaptrade", 1) => uri.AbsoluteUri == "https://api.snaptrade.com/accounts/all",
            ("snaptrade", 2) => uri.AbsoluteUri == $"https://api.snaptrade.com/accounts/{account}/balances/v2",
            ("snaptrade", 3) => uri.AbsoluteUri == $"https://api.snaptrade.com/accounts/{account}/positions/all",
            ("schwab", 1) => uri.AbsoluteUri == "https://api.schwabapi.com/trader/v1/accounts/accountNumbers",
            // The reader resolves this opaque hash from the selected account number in response one.
            ("schwab", 2) => uri.AbsolutePath.Split('/') is ["", "trader", "v1", "accounts", var hash]
                && VerificationTarget.Identifier(hash)
                && uri.AbsoluteUri == $"https://api.schwabapi.com/trader/v1/accounts/{hash}?fields=positions",
            ("ibkr-web", 1) => uri.AbsoluteUri == "https://localhost:5000/v1/api/portfolio/accounts",
            ("ibkr-web", 2) => uri.AbsoluteUri == $"https://localhost:5000/v1/api/portfolio2/{account}/positions",
            ("ibkr-web", 3) => uri.AbsoluteUri == $"https://localhost:5000/v1/api/portfolio/{account}/ledger",
            ("robinhood", 1) => uri.AbsoluteUri == $"https://localhost:{target.Port}/accounts",
            ("robinhood", 2) => uri.AbsoluteUri == $"https://localhost:{target.Port}/accounts/{account}/portfolio",
            _ => false
        };
    }
}
