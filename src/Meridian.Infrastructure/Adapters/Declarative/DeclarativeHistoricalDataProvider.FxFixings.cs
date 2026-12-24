using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.ReferenceRates;
using Meridian.Contracts.SecurityMaster;
using Meridian.ProviderSdk.Declarative;

namespace Meridian.Infrastructure.Adapters.Declarative;

/// <summary>
/// The reference exchange-rate fixing capability of a declarative provider instance. It shares the
/// instance's credential, host confinement, request budget and concurrency gate.
/// </summary>
/// <remarks>
/// Admission is all-or-nothing, like the compiled ECB source: a response with an unreadable date, a
/// rate that is not a positive number, two different rates for one date, another base currency or a
/// currency that was not asked for yields no fixing at all. An explicit null is a date the publisher
/// did not fix; it is counted and never becomes a rate or is filled from another date.
/// </remarks>
public sealed partial class DeclarativeHistoricalDataProvider
{
    private const int MaxFixingCurrencies = 40;
    private const int MaxQuotedUnits = 1_000_000;

    /// <summary>Whether this instance's definition declares exchange-rate fixings.</summary>
    public bool SupportsFxFixings => _spec.FxFixings is not null;

    /// <summary>
    /// Fixings for the named currencies in the inclusive window. Every fixing cites the instance
    /// revision it was read under, and that revision is retained before anything is returned.
    /// </summary>
    /// <exception cref="ArgumentException">The currencies or window cannot be requested.</exception>
    /// <exception cref="InvalidDataException">The response could not be admitted. Nothing was accepted.</exception>
    /// <exception cref="InvalidOperationException">The credential was refused, or evidence could not be retained.</exception>
    public async Task<ReferenceFxFixingBatch> GetFxFixingsAsync(
        IReadOnlyCollection<string> currencies, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        var spec = _spec.FxFixings ?? throw new NotSupportedException($"{Name} does not declare exchange-rate fixings.");
        var requested = NormalizeFixingRequest(spec, currencies, from, to);

        var fixings = new Dictionary<(string Currency, DateOnly Date), ReferenceFxFixingDto>();
        var digests = new List<string>();
        var excluded = 0;
        var bytesReceived = 0L;
        try
        {
            foreach (var asked in spec.RequestsEachCurrency ? requested : [string.Join(',', requested)])
            {
                ct.ThrowIfCancellationRequested();
                var url = BuildUrl(AsSymbolTemplate(spec.PathTemplate),
                    spec.QueryTemplate.Select(static q => KeyValuePair.Create(q.Key, AsSymbolTemplate(q.Value))).ToArray(),
                    spec.RequestDateFormat, null, asked, from, to, null);
                var body = await FetchPageAsync(url, asked, "declarative-fx-fixings", ct).ConfigureAwait(false);
                bytesReceived += body.Length;
                if (bytesReceived > MaxAcquisitionBytes)
                    throw RefusedFixings("the responses exceed the acquisition size limit");
                digests.Add(Sha256Digest.Compute(body));
                excluded += AdmitFixings(spec, body, spec.RequestsEachCurrency ? [asked] : requested, from, to, fixings);
            }
        }
        catch (Exception ex) when (TranslateFixingFailure(ex, ct) is { } translated)
        {
            Log.Warning("Declarative provider {Provider} exchange-rate fixing request failed ({Failure})", Name, translated.GetType().Name);
            throw translated;
        }

        // The fixings cite this revision, and an operator may approve an accounting rate from them.
        if (_evidence is not null && !await _evidence.RetainRevisionAsync(Log).ConfigureAwait(false))
            throw new InvalidOperationException($"{Name} could not retain the configuration revision its fixings cite, so nothing was returned.");

        return new ReferenceFxFixingBatch(Name, spec.BaseCurrency, from, to,
            fixings.Values.OrderBy(static f => f.FixingDate)
                .ThenBy(static f => f.BaseCurrency, StringComparer.Ordinal).ThenBy(static f => f.QuoteCurrency, StringComparer.Ordinal).ToArray(),
            excluded, _clock.GetUtcNow(),
            // One response is identified by its own digest; several by the digest of theirs, in request order.
            digests.Count == 1 ? digests[0] : Sha256Digest.ComputeUtf8(string.Join('\n', digests)));
    }

    /// <summary>Currency placeholders are filled by the shared URL builder, so encoding and host confinement stay in one place.</summary>
    private static string AsSymbolTemplate(string template) => template
        .Replace("{{currencies}}", "{{symbol}}", StringComparison.Ordinal)
        .Replace("{{currency}}", "{{symbol}}", StringComparison.Ordinal);

    private string[] NormalizeFixingRequest(DeclarativeFxFixingsSpec spec, IReadOnlyCollection<string> currencies, DateOnly from, DateOnly to)
    {
        ArgumentNullException.ThrowIfNull(currencies);
        if (from == default || to < from)
            throw new ArgumentException("A reference rate request needs a start date on or before its end date.");
        if (to.DayNumber - from.DayNumber > spec.MaxWindowDays)
            throw new ArgumentException($"Request at most {spec.MaxWindowDays} days of reference rates from {Name} at a time.");
        var requested = currencies
            .Select(static code => code?.Trim().ToUpperInvariant() ?? string.Empty)
            .Where(code => !string.Equals(code, spec.BaseCurrency, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (requested.Length is 0 or > MaxFixingCurrencies || requested.Any(static code => !IsCurrencyCode(code)))
            throw new ArgumentException($"Name between one and {MaxFixingCurrencies} three-letter currency codes other than {spec.BaseCurrency}.");
        if (spec.RateColumns.Count > 0 && requested.Where(code => !spec.RateColumns.ContainsKey(code)).ToArray() is { Length: > 0 } unmapped)
            throw new ArgumentException($"The {Name} connector maps no rate for {string.Join(", ", unmapped)}. Nothing was requested.");
        return requested;
    }

    /// <summary>Admits one response into <paramref name="fixings"/> and returns how many explicit nulls it held.</summary>
    private int AdmitFixings(
        DeclarativeFxFixingsSpec spec, byte[] body, string[] requested, DateOnly from, DateOnly to,
        Dictionary<(string Currency, DateOnly Date), ReferenceFxFixingDto> fixings)
    {
        JsonDocument document;
        try
        {
            StrictUtf8.GetCharCount(body);
            document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (Exception ex) when (ex is DecoderFallbackException or JsonException)
        {
            throw RefusedFixings("it is not valid JSON");
        }

        using (document)
        {
            if (!spec.RowsPath.TryRead(document.RootElement, out var rows) || rows.ValueKind != JsonValueKind.Array)
                throw RefusedFixings($"it has no array at '{spec.RowsPath}'");
            if (rows.GetArrayLength() > MaxAcquisitionRows)
                throw RefusedFixings("it exceeds the acquisition row limit");

            var excluded = 0;
            var seenColumns = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows.EnumerateArray())
            {
                if (!DateOnly.TryParseExact(ReadText(row, spec.DateField), spec.DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    throw RefusedFixings($"a row has no date in the declared format {spec.DateFormat}");
                if (spec.BaseCurrencyField is not null &&
                    !string.Equals(ProviderCurrencyCodes.Canonicalize(ReadText(row, spec.BaseCurrencyField)), spec.BaseCurrency, StringComparison.Ordinal))
                    throw RefusedFixings($"a rate is not quoted against {spec.BaseCurrency}");

                if (spec.RateField is null)
                {
                    foreach (var code in requested)
                    {
                        // A date can lack one currency's column; a currency no row has is a changed response.
                        if (!spec.RateColumns[code].TryRead(row, out var cell))
                            continue;
                        seenColumns.Add(code);
                        if (date >= from && date <= to)
                            excluded += AdmitFixing(spec, code, date, cell, 1, fixings);
                    }

                    continue;
                }

                var currency = spec.CurrencyField is null ? requested[0] : ProviderCurrencyCodes.Canonicalize(ReadText(row, spec.CurrencyField));
                if (currency is null || currency.Length != 3 || !currency.All(char.IsAsciiLetter))
                    throw RefusedFixings("a row does not name its currency");
                if (!requested.Contains(currency, StringComparer.Ordinal))
                {
                    if (spec.RequestNamesCurrencies)
                        throw RefusedFixings($"it holds {currency}, which was not requested");
                    continue; // The publisher answers with its whole table.
                }

                if (date < from || date > to)
                    continue;
                if (!spec.RateField.TryRead(row, out var value))
                    throw RefusedFixings("a row has no rate at the mapped field");
                excluded += AdmitFixing(spec, currency, date, value, ReadQuotedUnits(spec, row), fixings);
            }

            if (spec.RateField is null && rows.GetArrayLength() > 0 && requested.FirstOrDefault(code => !seenColumns.Contains(code)) is { } absent)
                throw RefusedFixings($"no row has the mapped {absent} column");
            return excluded;
        }
    }

    private int AdmitFixing(
        DeclarativeFxFixingsSpec spec, string currency, DateOnly date, JsonElement value, int units,
        Dictionary<(string Currency, DateOnly Date), ReferenceFxFixingDto> fixings)
    {
        if (value.ValueKind == JsonValueKind.Null)
            return 1;
        var original = value.ValueKind switch
        {
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.String => value.GetString()!.Trim(),
            _ => string.Empty
        };
        if (!decimal.TryParse(original, NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var published)
            || published <= 0m)
            throw RefusedFixings($"the {currency} rate for {date:yyyy-MM-dd} is not a positive number");

        var (baseSide, quoteSide) = spec.Quotation == DeclarativeFxQuotation.CurrencyPerBase
            ? (spec.BaseCurrency, currency)
            : (currency, spec.BaseCurrency);
        // Units are a power of ten, so the rate for one unit is exact.
        var fixing = new ReferenceFxFixingDto(Name, baseSide, quoteSide, date, published / units, original,
            $"{Name}@{_provenance.InstanceRevision} {baseSide}/{quoteSide}", spec.Description, units);
        if (fixings.TryGetValue((currency, date), out var existing))
        {
            if (existing.Rate != fixing.Rate)
                throw RefusedFixings($"it states two {currency} rates for {date:yyyy-MM-dd}");
            return 0;
        }

        fixings.Add((currency, date), fixing);
        return 0;
    }

    private int ReadQuotedUnits(DeclarativeFxFixingsSpec spec, JsonElement row)
    {
        if (spec.UnitsField is null)
            return 1;
        if (int.TryParse(ReadText(row, spec.UnitsField)?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var units))
        {
            for (var power = 1; power <= MaxQuotedUnits; power *= 10)
            {
                if (units == power)
                    return units;
            }
        }

        throw RefusedFixings("a row does not say how many units its rate is quoted for (1, 10, 100, ...)");
    }

    private InvalidDataException RefusedFixings(string reason)
        => new($"The response from {Name} was refused: {reason}. Nothing was accepted from this response.");

    /// <summary>
    /// Maps transport failures to the exceptions reference-rate consumers already handle. Text is
    /// fixed or names only the instance, never a request URL. Null leaves the exception as it is.
    /// </summary>
    private Exception? TranslateFixingFailure(Exception ex, CancellationToken ct) => ex switch
    {
        OperationCanceledException when ct.IsCancellationRequested => null,
        UnauthorizedAccessException => new InvalidOperationException(
            $"{Name} refused the instance's credential. Check secret reference '{_secretReference ?? "(none)"}'.", ex),
        DeclarativeResponseRejectedException => new InvalidDataException(ex.Message, ex),
        Polly.Timeout.TimeoutRejectedException or OperationCanceledException => new TimeoutException($"{Name} did not answer in time.", ex),
        HttpRequestException { StatusCode: { } status } => new HttpRequestException($"{Name} answered HTTP {(int)status}.", ex, status),
        HttpRequestException => new HttpRequestException($"{Name} could not be reached.", ex, (HttpStatusCode?)null),
        _ => null
    };

    private static bool IsCurrencyCode(string code) => code.Length == 3 && code.All(char.IsAsciiLetterUpper);
}
