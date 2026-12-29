using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution.Logging;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.ProviderSdk.Declarative;

namespace Meridian.Infrastructure.Adapters.Declarative;

/// <summary>
/// The corporate-action capability of a declarative provider instance. It shares the instance's
/// identity, credential, host confinement, request budget, concurrency gate and instrument map
/// with the historical-bar capability: one configured connection, several read capabilities.
/// </summary>
/// <remarks>
/// <para>
/// Admission is fail-closed. A row with a missing or malformed mapped value, a negative amount, a
/// non-positive split ratio, another instrument, or values that conflict with another row for the
/// same event makes the fetch <see cref="CorporateActionFetchStatus.Partial"/>, which Security
/// Master ingest withholds. Rows whose type code the definition does not map are not admitted and
/// are reported in the coverage as not requested, never guessed.
/// </para>
/// <para>
/// Observations are always <see cref="CorporateActionProviderReleaseStatusDto.ReviewOnly"/>: a
/// definition cannot certify itself as acceptance-grade evidence.
/// </para>
/// </remarks>
public sealed partial class DeclarativeHistoricalDataProvider
{
    /// <summary>Scope label for cash-dividend failures and coverage.</summary>
    public const string CashDividendScope = "cash-dividend";

    /// <summary>Scope label for split failures and coverage.</summary>
    public const string SplitScope = "split";

    /// <summary>Whether this instance's definition declares the corporate-action capability.</summary>
    public bool SupportsCorporateActions => _spec.CorporateActions is not null;

    /// <summary>Upstream source this instance redistributes, for independent-confirmation counting.</summary>
    public string UpstreamLineage => _spec.UpstreamLineage;

    /// <summary>Reference recorded on every corporate-action observation from this instance.</summary>
    public string EvidenceReference => $"declarative:{_provenance.InstanceId}";

    /// <summary>
    /// Fetches cash dividends and splits for <paramref name="ticker"/> from the definition's
    /// history start to today. Never throws for provider failures; caller cancellation is rethrown.
    /// </summary>
    public async Task<CorporateActionFetchResult> FetchCorporateActionsAsync(
        string ticker, Guid securityId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(ticker);
        ct.ThrowIfCancellationRequested();
        var actions = _spec.CorporateActions;
        if (actions is null)
            return CorporateActionFetchResult.Unavailable($"{Name} does not declare the corporate-action capability.");
        if (_spec.AuthenticationType != DeclarativeAuthenticationType.None && string.IsNullOrEmpty(_secret))
            return CorporateActionFetchResult.Failed("credentials-missing");

        var symbol = ticker.Trim();
        var from = actions.HistoryStart;
        var to = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
        if (from > to)
            return Completed([], new AdmissionTally(), from, to);

        var (map, mapDiagnostics) = await CombineInstrumentMapAsync(symbol, ct).ConfigureAwait(false);
        if (map is null)
            return new CorporateActionFetchResult([], CorporateActionFetchStatus.Unavailable, [new("ambiguous-instrument")])
            {
                Reason = $"{Name} cannot attribute {symbol}: {mapDiagnostics.FirstOrDefault()?.Message}. Nothing was requested."
            };

        var resolution = map.Resolve(symbol, from, to);
        if (!resolution.CanServe || resolution.Unresolved.Count > 0)
            return new CorporateActionFetchResult([], resolution.CanServe ? CorporateActionFetchStatus.Incomplete : CorporateActionFetchStatus.Unavailable,
                [new("unresolved-instrument")])
            {
                Reason = $"{Name} has no provider identifier for {symbol} over part or all of {from:yyyy-MM-dd}..{to:yyyy-MM-dd}; nothing was requested."
            };

        var documents = new List<JsonDocument>();
        var rows = new List<(JsonElement Row, string ProviderSymbol, DateOnly? From, DateOnly? To)>();
        var bytesReceived = 0L;
        var pages = 0;
        try
        {
            foreach (var segment in resolution.Segments)
            {
                var providerSymbol = PresentSymbol(segment.ProviderSymbol);
                var seenCursors = new HashSet<string>(StringComparer.Ordinal);
                string? cursor = null;
                do
                {
                    ct.ThrowIfCancellationRequested();
                    if (pages >= MaxAcquisitionPages || (actions.CursorPath is not null && pages >= actions.MaxPages))
                        return CorporateActionFetchResult.Incomplete(
                            $"{Name} reached its page limit before the provider finished the corporate-action history for {symbol}.",
                            rows.Count);

                    var url = BuildUrl(actions.PathTemplate, actions.QueryTemplate, actions.RequestDateFormat, actions.CursorParameter,
                        providerSymbol, segment.From, segment.To, cursor);
                    var body = await FetchPageAsync(url, symbol, "declarative-corporate-actions", ct).ConfigureAwait(false);
                    pages++;
                    bytesReceived += body.Length;
                    if (bytesReceived > MaxAcquisitionBytes)
                        return CorporateActionFetchResult.Failed("acquisition-byte-limit");

                    JsonDocument document;
                    try
                    {
                        StrictUtf8.GetCharCount(body);
                        document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 64 });
                    }
                    catch (Exception ex) when (ex is DecoderFallbackException or JsonException)
                    {
                        return CorporateActionFetchResult.Failed("invalid-response");
                    }

                    documents.Add(document);
                    if (!actions.RowsPath.TryRead(document.RootElement, out var rowArray) || rowArray.ValueKind != JsonValueKind.Array)
                        return CorporateActionFetchResult.Failed("invalid-response");
                    if (rowArray.GetArrayLength() > MaxAcquisitionRows - rows.Count)
                        return CorporateActionFetchResult.Failed("acquisition-row-limit");
                    foreach (var row in rowArray.EnumerateArray())
                        rows.Add((row, providerSymbol, segment.From, segment.To));

                    cursor = null;
                    if (actions.CursorPath is not null && actions.CursorPath.TryRead(document.RootElement, out var next))
                    {
                        cursor = next.ValueKind switch
                        {
                            JsonValueKind.Null => null,
                            JsonValueKind.String => next.GetString(),
                            JsonValueKind.Number => next.GetRawText(),
                            _ => "\0invalid"
                        };
                        if (cursor == "\0invalid")
                            return CorporateActionFetchResult.Failed("invalid-cursor");
                        if (string.IsNullOrEmpty(cursor))
                            cursor = null;
                    }

                    if (cursor is not null && !seenCursors.Add(cursor))
                        return CorporateActionFetchResult.Failed("repeated-cursor");
                } while (cursor is not null);
            }

            var (commands, failures, tally) = AdmitCorporateActions(actions, symbol, securityId, rows);
            if (_evidence is not null)
                await _evidence.RetainRevisionAsync(Log).ConfigureAwait(false);
            if (failures.Count > 0)
            {
                Log.Warning("Declarative provider {Provider} withheld corporate actions for {Symbol}: {Failures}",
                    Name, LogSanitizer.Sanitize(symbol), string.Join(", ", failures.Select(static f => $"{f.Scope}:{f.Code}")));
                return new CorporateActionFetchResult(commands, CorporateActionFetchStatus.Partial, failures)
                {
                    Reason = $"{Name} returned corporate-action rows for {symbol} that could not be admitted; the fetch is withheld.",
                    Coverage = BuildCoverage(actions, from, to, tally, complete: false)
                };
            }

            return Completed(commands, tally, from, to);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Log.Warning("Declarative provider {Provider} corporate-action fetch failed for {Symbol}", Name, LogSanitizer.Sanitize(symbol));
            return ex switch
            {
                UnauthorizedAccessException => CorporateActionFetchResult.Failed("unauthorized"),
                DeclarativeResponseRejectedException => CorporateActionFetchResult.Failed("invalid-response"),
                ArgumentException => CorporateActionFetchResult.Failed("invalid-request"),
                _ => CorporateActionFetchResult.FromException(ex)
            };
        }
        finally
        {
            foreach (var document in documents)
                document.Dispose();
        }
    }

    private CorporateActionFetchResult Completed(
        IReadOnlyList<CorporateActionCommand> commands, AdmissionTally tally, DateOnly from, DateOnly to)
        => CorporateActionFetchResult.Complete(commands) with
        {
            Coverage = BuildCoverage(_spec.CorporateActions!, from, to, tally, complete: true)
        };

    private sealed class AdmissionTally
    {
        public int Dividends { get; set; }
        public int Splits { get; set; }
        public SortedDictionary<string, int> Unmapped { get; } = new(StringComparer.Ordinal);
    }

    private CorporateActionFetchCoverage BuildCoverage(
        DeclarativeCorporateActionsSpec actions, DateOnly from, DateOnly to, AdmissionTally tally, bool complete)
    {
        var status = complete ? CorporateActionTypeCoverageStatus.Complete : CorporateActionTypeCoverageStatus.Incomplete;
        var types = new List<CorporateActionTypeCoverage>();
        if (actions.CashDividendCodes.Count > 0)
            types.Add(new(CashDividendScope, status, tally.Dividends));
        if (actions.SplitCodes.Count > 0)
            types.Add(new(SplitScope, status, tally.Splits));
        foreach (var (code, count) in tally.Unmapped)
            types.Add(new(code, CorporateActionTypeCoverageStatus.NotRequested, count,
                Reason: "The definition does not map this provider type code; its rows were not admitted."));
        return new CorporateActionFetchCoverage(
            actions.PathTemplate, "exDate", from, to,
            _spec.Markets.Count == 0 ? "unspecified" : string.Join(',', _spec.Markets),
            $"{EvidenceReference}@{_provenance.InstanceRevision}", types);
    }

    private sealed record ActionCandidate(string Family, (string Id, string? Version) Key, DateOnly ExDate, string Economics, CorporateActionCommand? Command);

    private (List<CorporateActionCommand> Commands, List<CorporateActionFetchFailure> Failures, AdmissionTally Tally) AdmitCorporateActions(
        DeclarativeCorporateActionsSpec actions,
        string symbol,
        Guid securityId,
        List<(JsonElement Row, string ProviderSymbol, DateOnly? From, DateOnly? To)> rows)
    {
        var failures = new List<CorporateActionFetchFailure>();
        var tally = new AdmissionTally();
        var candidates = new List<ActionCandidate>();
        var observedAt = _clock.GetUtcNow();
        void Fail(string code, string? scope)
        {
            if (!failures.Any(f => f.Code == code && f.Scope == scope))
                failures.Add(new CorporateActionFetchFailure(code, Scope: scope));
        }

        foreach (var (row, providerSymbol, segmentFrom, segmentTo) in rows)
        {
            if (row.ValueKind != JsonValueKind.Object)
            {
                Fail(ProviderCorporateActionObservation.InvalidRecordCode, null);
                continue;
            }

            var rawType = ReadText(row, actions.TypeField);
            if (string.IsNullOrWhiteSpace(rawType))
            {
                Fail(ProviderCorporateActionObservation.MissingFieldCode, null);
                continue;
            }

            var code = rawType.Trim().ToUpperInvariant();
            var family = actions.CashDividendCodes.Contains(code) ? CashDividendScope
                : actions.SplitCodes.Contains(code) ? SplitScope
                : null;
            if (family is null)
            {
                tally.Unmapped[code] = tally.Unmapped.TryGetValue(code, out var seen) ? seen + 1 : 1;
                continue;
            }

            switch (ReadActionDate(row, actions.ExDateField, actions.DateFormat, out var exDate))
            {
                case DateRead.Missing:
                    Fail(ProviderCorporateActionObservation.MissingFieldCode, family);
                    continue;
                case DateRead.Invalid:
                    Fail(ProviderCorporateActionObservation.InvalidRecordCode, family);
                    continue;
            }

            if ((segmentFrom.HasValue && exDate < segmentFrom.Value) || (segmentTo.HasValue && exDate > segmentTo.Value))
                continue; // Outside the requested period under this identifier: not what was asked for.

            if (actions.SymbolField is not null)
            {
                var rowSymbol = ReadText(row, actions.SymbolField)?.Trim();
                if (rowSymbol is null ||
                    (!string.Equals(rowSymbol, providerSymbol, StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(rowSymbol, symbol, StringComparison.OrdinalIgnoreCase)))
                {
                    Fail(rowSymbol is null ? ProviderCorporateActionObservation.MissingFieldCode : "instrument-mismatch", family);
                    continue;
                }
            }

            DateOnly? recordDate = null, payableDate = null;
            if (!TryReadOptionalDate(row, actions.RecordDateField, actions.DateFormat, out recordDate) ||
                !TryReadOptionalDate(row, actions.PayableDateField, actions.DateFormat, out payableDate))
            {
                Fail(ProviderCorporateActionObservation.InvalidRecordCode, family);
                continue;
            }

            var eventId = ReadText(row, actions.EventIdField)?.Trim();
            var eventVersion = ReadText(row, actions.EventVersionField)?.Trim();
            if (string.IsNullOrWhiteSpace(eventVersion))
                eventVersion = null;
            if (string.IsNullOrWhiteSpace(eventId))
            {
                if (eventVersion is not null)
                {
                    Fail(ProviderCorporateActionObservation.MissingFieldCode, family);
                    continue;
                }

                // The revision identifies the connector, not an individual action in its history.
                var identity = FormattableString.Invariant($"{securityId:D}|{family}|{exDate:yyyy-MM-dd}");
                eventId = $"synthetic-{Sha256Digest.ComputeUtf8(identity)}";
            }

            var key = (eventId, eventVersion);
            var rowDigest = "sha256:" + CorporateActionSourceProposalReplayComparer.ComputeSourceContentHash(row);
            var description = $"{_spec.DisplayName} ({_provenance.InstanceId}) type '{rawType.Trim()}'.";
            CorporateActionCommand command;
            string economics;
            if (family == CashDividendScope)
            {
                var amount = ProviderCorporateActionObservation.ClassifyCashDividend(ReadNumber(row, actions.CashAmountField, out var malformed));
                if (malformed || amount.State == CorporateActionObservationState.Invalid)
                {
                    Fail(ProviderCorporateActionObservation.InvalidRecordCode, family);
                    continue;
                }

                if (amount.State == CorporateActionObservationState.Missing)
                {
                    Fail(ProviderCorporateActionObservation.MissingFieldCode, family);
                    continue;
                }

                if (amount.State == CorporateActionObservationState.Neutral)
                {
                    candidates.Add(new ActionCandidate(family, key, exDate, "neutral", null));
                    continue;
                }

                var currency = actions.Currency;
                if (actions.CurrencyField is not null)
                {
                    if (!ProviderCurrencyCodes.TryNormalize(ReadText(row, actions.CurrencyField), out currency, out _))
                    {
                        Fail("currency-unsupported", family);
                        continue;
                    }

                    if (currency is null || currency.Length != 3 || !currency.All(char.IsAsciiLetterUpper))
                    {
                        Fail(currency is null ? ProviderCorporateActionObservation.MissingFieldCode : "currency-invalid", family);
                        continue;
                    }
                }

                economics = $"{amount.Value!.Value.ToString("G29", CultureInfo.InvariantCulture)}|{currency}";
                command = new CorporateActionCommand(securityId, CorporateActionEventTypes.Dividend, exDate, recordDate, payableDate,
                    amount.Value, currency, null, null, description, Name, eventId, eventVersion, observedAt, rowDigest, EvidenceReference);
            }
            else
            {
                decimal? from, to;
                CorporateActionObservation ratio;
                bool malformed;
                if (actions.SplitFactorField is not null)
                {
                    from = 1m;
                    to = ReadNumber(row, actions.SplitFactorField, out malformed);
                    ratio = ProviderCorporateActionObservation.ClassifySplitFactor(to);
                }
                else
                {
                    to = ReadNumber(row, actions.SplitNewSharesField, out var newMalformed);
                    from = ReadNumber(row, actions.SplitOldSharesField, out var oldMalformed);
                    malformed = newMalformed || oldMalformed;
                    ratio = ProviderCorporateActionObservation.ClassifySplitRatio(to, from);
                }

                if (malformed || ratio.State == CorporateActionObservationState.Invalid)
                {
                    Fail(ProviderCorporateActionObservation.InvalidRecordCode, family);
                    continue;
                }

                if (ratio.State == CorporateActionObservationState.Missing)
                {
                    Fail(ProviderCorporateActionObservation.MissingFieldCode, family);
                    continue;
                }

                if (ratio.State == CorporateActionObservationState.Neutral)
                {
                    candidates.Add(new ActionCandidate(family, key, exDate, "neutral", null));
                    continue;
                }

                economics = $"{from!.Value.ToString("G29", CultureInfo.InvariantCulture)}:{to!.Value.ToString("G29", CultureInfo.InvariantCulture)}";
                command = new CorporateActionCommand(securityId,
                    ratio.Value < 1m ? CorporateActionEventTypes.ReverseStockSplit : CorporateActionEventTypes.StockSplit,
                    exDate, recordDate, payableDate, null, null, from, to, description, Name, eventId, eventVersion, observedAt,
                    rowDigest, EvidenceReference);
            }

            economics += $"|{recordDate:yyyy-MM-dd}|{payableDate:yyyy-MM-dd}";
            candidates.Add(new ActionCandidate(family, key, exDate, economics, command));
        }

        var commands = new List<CorporateActionCommand>();
        foreach (var group in candidates.GroupBy(static c => c.Key))
        {
            if (group.Select(static c => (c.Family, c.ExDate, c.Economics)).Distinct().Count() > 1)
            {
                // Two different statements of one event: neither is admitted, and the fetch is withheld.
                Fail(ProviderCorporateActionObservation.ConflictingObservationCode, group.First().Family);
                continue;
            }

            var admitted = group.First();
            // A neutral observation can contradict an event, but is never an action to apply.
            if (admitted.Command is null)
                continue;
            commands.Add(admitted.Command);
            if (admitted.Family == CashDividendScope)
                tally.Dividends++;
            else
                tally.Splits++;
        }

        commands.Sort(static (left, right) =>
        {
            var byDate = left.ExDate.CompareTo(right.ExDate);
            return byDate != 0 ? byDate : string.CompareOrdinal(left.ActionType, right.ActionType);
        });
        return (commands, failures, tally);
    }

    private enum DateRead
    {
        Read,
        Missing,
        Invalid
    }

    private static DateRead ReadActionDate(JsonElement row, DeclarativeJsonPath path, string format, out DateOnly date)
    {
        date = default;
        if (!path.TryRead(row, out var value) || value.ValueKind == JsonValueKind.Null)
            return DateRead.Missing;
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
        if (string.IsNullOrWhiteSpace(text))
            return DateRead.Missing;
        return DateOnly.TryParseExact(text.Trim(), format, CultureInfo.InvariantCulture, DateTimeStyles.None, out date)
            ? DateRead.Read
            : DateRead.Invalid;
    }

    private static bool TryReadOptionalDate(JsonElement row, DeclarativeJsonPath? path, string format, out DateOnly? date)
    {
        date = null;
        if (path is null)
            return true;
        switch (ReadActionDate(row, path, format, out var value))
        {
            case DateRead.Read:
                date = value;
                return true;
            case DateRead.Missing:
                return true;
            default:
                return false;
        }
    }

    private static string? ReadText(JsonElement row, DeclarativeJsonPath? path)
    {
        if (path is null || !path.TryRead(row, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    /// <summary>Reads a number; absent or null is missing (never zero), anything else non-numeric is malformed.</summary>
    private static decimal? ReadNumber(JsonElement row, DeclarativeJsonPath? path, out bool malformed)
    {
        malformed = false;
        if (path is null || !path.TryRead(row, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String &&
            decimal.TryParse(value.GetString(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out number))
            return number;
        malformed = true;
        return null;
    }
}
