using System.Collections.Immutable;

namespace Meridian.Contracts.Domain.Models;

/// <summary>
/// One symbol's observed BBO. Current observations stay available to monitoring
/// under backpressure. Price consumers may use only an admitted selection.
/// </summary>
public sealed class QuoteSelection
{
    // No set allocation on ordinary clock advances or ordered updates on one stream.
    // On clock ties remember all admitted identities, including a suppressed reopening.
    private readonly ClockHistory? _history;
    // Only a refusal at the same instant needs the book a replay will see.
    // A refused provider switch must never supply sequence proof for reopening.
    private readonly QuoteSelection? _retained;

    private QuoteSelection(BboQuotePayload payload, string? source, bool admitted, ClockHistory? history = null,
        QuoteSelection? retained = null)
    {
        Payload = payload;
        Source = source;
        Admitted = admitted;
        _history = history;
        _retained = retained;
    }

    public BboQuotePayload Payload { get; }
    public string? Source { get; }
    public bool Admitted { get; }

    /// <summary>
    /// A refused publication is missing from a replay. Do not let a conflicting
    /// retry become the only retained copy of its sequence, even across a handoff.
    /// </summary>
    public bool ConflictsWithRefusal(BboQuotePayload candidate, string? source)
    {
        if (Admitted && (_history is null || _history.Refusals.IsEmpty) || candidate.CompareSourceTime(Payload) != 0)
            return false;
        if (candidate.IsProviderSequence && _history is not null &&
            _history.Refusals.TryGetValue((source, candidate.Origin?.Feed), out var refused) &&
            (candidate.SequenceNumber < refused.SequenceNumber ||
             candidate.SequenceNumber == refused.SequenceNumber && !SameObservation(refused, candidate)))
            return true;

        if (Admitted || candidate.Supersedes(Payload, Source == source))
            return false;
        // A rejected withdrawal still bars an unproven reopening.
        return Source != source || !SameObservation(Payload, candidate);
    }

    /// <summary>
    /// Keep the result even if only its history changed. A new selection has a
    /// different instance from the prior state and contains the incoming payload.
    /// </summary>
    public static QuoteSelection Select(QuoteSelection? prior, BboQuotePayload next, string? source, bool admitted = true)
    {
        if (prior is null)
            return new(next, source, admitted);
        var order = next.CompareSourceTime(prior.Payload);
        if (order != 0)
            return order > 0 ? new(next, source, admitted) : prior;
        if (prior.ConflictsWithRefusal(next, source))
            return prior;

        var sameSource = source == prior.Source;
        var previous = prior.Payload;
        var sequenced = sameSource && previous.Origin?.Feed == next.Origin?.Feed &&
                        previous.IsProviderSequence && next.IsProviderSequence;
        if (sequenced)
        {
            // A rejected sequence can be retried with identical content only.
            if (next.SequenceNumber < previous.SequenceNumber ||
                next.SequenceNumber == previous.SequenceNumber &&
                (prior.Admitted || !admitted || !SameObservation(previous, next)))
                return prior;
            if (admitted && prior._history is null)
                return new(next, source, true);
        }

        var wins = (sequenced || next.Supersedes(previous, sameSource)) &&
            (prior._retained is not { } retained || next.Supersedes(retained.Payload, source == retained.Source));
        if (!wins && !admitted && !next.IsProviderSequence)
            return prior;

        var history = prior._history ?? ClockHistory.Empty.Record(previous, prior.Source, prior.Admitted)!;
        var updated = history.Record(next, source, admitted);
        if (updated is null)
            return prior;
        if (!wins)
            return ReferenceEquals(history, updated) ? prior : new(previous, prior.Source, prior.Admitted, updated, prior._retained);

        // A queue refusal can invalidate a price, but must leave the retry eligible.
        return new(next, source, admitted, updated, admitted ? null : prior.Admitted ? prior : prior._retained);
    }

    private static bool SameObservation(BboQuotePayload left, BboQuotePayload right) =>
        left.IsProviderSequence == right.IsProviderSequence && (!left.IsProviderSequence || left.SequenceNumber == right.SequenceNumber) &&
        left.BidPrice == right.BidPrice && left.AskPrice == right.AskPrice &&
        left.BidSize == right.BidSize && left.AskSize == right.AskSize &&
        left.NativeIdentity() == right.NativeIdentity();

    private sealed record ClockHistory(
        ImmutableDictionary<(string? Source, string? Feed), long> Sequences,
        ImmutableDictionary<(string? Source, string? Feed), BboQuotePayload> Refusals,
        ImmutableHashSet<(string? Source, string Identity)> Observations)
    {
        public static readonly ClockHistory Empty = new(
            ImmutableDictionary<(string?, string?), long>.Empty,
            ImmutableDictionary<(string?, string?), BboQuotePayload>.Empty,
            ImmutableHashSet<(string?, string)>.Empty);

        public ClockHistory? Record(BboQuotePayload quote, string? source, bool admitted)
        {
            if (quote.IsProviderSequence)
            {
                var stream = (source, quote.Origin?.Feed);
                if (Sequences.TryGetValue(stream, out var high) && high >= quote.SequenceNumber)
                    return null;
                return admitted
                    ? this with { Sequences = Sequences.SetItem(stream, quote.SequenceNumber), Refusals = Refusals.Remove(stream) }
                    : this with { Refusals = Refusals.SetItem(stream, quote) };
            }
            if (quote.NativeIdentity() is not { } id)
                return this;
            var key = (source, id);
            if (Observations.Contains(key))
                return null;
            return admitted ? this with { Observations = Observations.Add(key) } : this;
        }
    }
}
