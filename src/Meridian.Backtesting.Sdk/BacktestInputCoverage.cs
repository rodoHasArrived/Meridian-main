using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Backtesting.Sdk;

/// <summary>Coverage observed from the exact inputs consumed by a native replay.</summary>
public sealed record BacktestInputCoverage(
    decimal RequiredSessionFraction,
    IReadOnlyList<BacktestInstrumentCoverage> Instruments,
    IReadOnlyList<BacktestDataRevision> Revisions)
{
    /// <summary>Counts of replayed bars by effective symbol and observed source.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BacktestSourceCount>? SourceMix { get; init; }

    /// <summary>
    /// The run read stored data received up to this instant: the request's cutoff, or for a run
    /// without one the later of its start and the newest receipt it read. Set
    /// <see cref="BacktestRequest.DataReceivedThroughUtc"/> to it to repeat the run on the same data.
    /// Null on results recorded before cutoffs existed.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? DataReceivedThroughUtc { get; init; }

    /// <summary>The part of <see cref="SourceMix"/> replayed as warm-up before the window. Run-local.</summary>
    [JsonIgnore]
    public IReadOnlyList<BacktestSourceCount> WarmupSourceMix { get; init; } = [];

    /// <summary>Instruments with stored bars the replay left out because they are not daily. Run-local.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> NonDailyBarSymbols { get; init; } = [];

    /// <summary>Run-local identity, quantity and grid inputs, absent on legacy results.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReplaySecurityInput>? SecurityInputs { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OmittedReplaySecurityInputs? OmittedSecurityInputs { get; init; }

    [JsonIgnore]
    public string? SecurityInputsHash
    {
        get
        {
            if (SecurityInputs is not { Count: > 0 })
                return OmittedSecurityInputs is { Instruments: > 0, TickChanges: >= 0 } omitted
                    && Sha256Digest.IsCanonical(omitted.ContentHash) ? omitted.ContentHash : null;

            var canonical = new StringBuilder("meridian.replay-security-inputs.v1|");
            void Add(object? value)
            {
                var text = value switch
                {
                    DateTimeOffset instant => instant.UtcTicks.ToString(CultureInfo.InvariantCulture),
                    decimal number => number.ToString("G29", CultureInfo.InvariantCulture),
                    null => "",
                    _ => Convert.ToString(value, CultureInfo.InvariantCulture)!
                };
                AppendField(canonical, text);
            }

            foreach (var row in SecurityInputs.OrderBy(r => r.Symbol, StringComparer.Ordinal))
            {
                Add(row.Symbol);
                Add(row.From);
                Add(row.Through);
                Add(row.IdentityAsOf);
                Add(row.IdentityLookup);
                Add(row.WindowOwnerId);
                Add(row.WindowOwnerActive);
                Add(row.SecurityId);
                Add(row.StreamVersion);
                Add(row.Status);
                Add(row.CanonicalSecurityId);
                Add(row.CanonicalStreamVersion);
                Add(row.LotUnit);
                Add(row.Multiplier);
                Add(row.TickLookup);
                Add(row.TickChanges.Count);
                foreach (var change in row.TickChanges)
                {
                    Add(change.EffectiveAt);
                    Add(change.TickSize);
                    Add(change.ObservedAsOf);
                }
                // The lower-case marker cannot be mistaken for the next row's symbol.
                if (row.TermsRecordedLater is { } later)
                {
                    Add("terms-recorded-later");
                    Add(later.Basis);
                    Add(later.AppliesFrom);
                    Add(later.RecordedAt);
                    if (later.TickerRecordedFrom is { } tickerFrom)
                    {
                        Add("ticker-recorded-from");
                        Add(tickerFrom);
                    }
                }
            }
            return Sha256Digest.ComputeUtf8(canonical.ToString());
        }
    }

    /// <summary>Identity of the observed bar distribution, independent of replay order.</summary>
    [JsonIgnore]
    public string? SourceMixHash
    {
        get
        {
            if (SourceMix is not { Count: > 0 })
                return null;

            var canonical = new StringBuilder("meridian.backtest-source-mix.v1|");
            foreach (var row in SourceMix.OrderBy(static item => item.Symbol, StringComparer.Ordinal)
                         .ThenBy(static item => item.Source, StringComparer.Ordinal))
            {
                AppendField(canonical, row.Symbol);
                AppendField(canonical, row.Source);
                canonical.Append(row.Bars.ToString(CultureInfo.InvariantCulture)).Append('|');
            }

            return Sha256Digest.ComputeUtf8(canonical.ToString());
        }
    }

    private static void AppendField(StringBuilder builder, string value) =>
        builder.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value).Append('|');
}

public sealed record BacktestSourceCount(string Symbol, string Source, long Bars);

public sealed record BacktestInstrumentCoverage(
    string Instrument,
    string Status,
    string? Calendar,
    int ObservedSessions,
    int? ExpectedSessions,
    IReadOnlyList<DateOnly> MissingSessions);

public sealed record BacktestDataRevision(string RevisionId, string ContentHash, string ServingProvider, string Instrument, string Granularity);
