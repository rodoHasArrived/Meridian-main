using FluentAssertions;
using Meridian.Contracts.Operations;

namespace Meridian.Tests.Contracts;

/// <summary>
/// The incremental history must produce exactly the tags that freezing, deduplicating and
/// serializing the whole retained list produces, since those tags are journal provenance.
/// </summary>
public sealed class MarketDataInputEvidenceHistoryTests
{
    [Fact]
    public void EmptyHistory_ProducesTheSameTagsAsCreatingFromAnEmptyList()
    {
        var history = new MarketDataInputEvidenceHistory([]);

        history.Count.Should().Be(0);
        history.ToTags().Should().Equal(MarketDataInputEvidenceTags.Create([]));
    }

    [Fact]
    public void RandomAppendSequences_MatchConcatDistinctThenCreate()
    {
        var random = new Random(20261207);
        for (var trial = 0; trial < 200; trial++)
        {
            var firstBatch = RandomBatch(random);
            var history = new MarketDataInputEvidenceHistory(firstBatch);
            IReadOnlyList<MarketDataInputEvidence> expected = MarketDataInputEvidenceTags.Freeze(firstBatch)!;

            var appends = random.Next(0, 12);
            for (var step = 0; step < appends; step++)
            {
                // The portfolio appends frozen fill inputs; raw batches cover callers that do not.
                var batch = RandomBatch(random);
                IReadOnlyList<MarketDataInputEvidence> appended = random.Next(2) == 0
                    ? MarketDataInputEvidenceTags.Freeze(batch)!
                    : batch;
                history.Append(appended);
                expected = expected.Concat(MarketDataInputEvidenceTags.Freeze(appended.ToArray())!).Distinct().ToArray();

                history.Items.Should().Equal(expected);
                history.ToTags().Should().Equal(MarketDataInputEvidenceTags.Create(expected),
                    $"trial {trial} step {step} must serialize identically to the full-list path");
            }
        }
    }

    [Fact]
    public void Tags_RoundTripThroughRead()
    {
        var inputs = new MarketDataInputEvidence[]
        {
            new(ProviderId: "stooq", EventReference: "stooq:SPY:HistoricalBar:1:2026-01-02T21:00:00.0000000+00:00",
                ObservedAt: new DateTimeOffset(2026, 1, 2, 21, 0, 0, TimeSpan.Zero), QualityScore: .95),
            new(EvidenceIssue: "The opening position has no retained market-input coverage.")
        };
        var history = new MarketDataInputEvidenceHistory(inputs);

        MarketDataInputEvidenceTags.Read(history.ToTags()).Should().Equal(inputs);
    }

    [Fact]
    public void Copy_IsIndependentOfLaterAppends()
    {
        var history = new MarketDataInputEvidenceHistory([new MarketDataInputEvidence(ProviderId: "a")]);
        var copy = history.Copy();

        history.Append([new MarketDataInputEvidence(ProviderId: "b")]);
        copy.Append([new MarketDataInputEvidence(ProviderId: "c")]);

        history.Items.Select(static item => item.ProviderId).Should().Equal("a", "b");
        copy.Items.Select(static item => item.ProviderId).Should().Equal("a", "c");
        copy.ToTags().Should().Equal(MarketDataInputEvidenceTags.Create(copy.Items));
    }

    [Fact]
    public void Snapshots_KeepTheirPointInTime_WhileTheHistoryGrows()
    {
        var random = new Random(20261223);
        var history = new MarketDataInputEvidenceHistory([]);
        var retained = new List<(MarketDataInputEvidenceSnapshot Snapshot, string Expected)>
        {
            (history.Snapshot(), InputsTag(MarketDataInputEvidenceTags.Create([])))
        };

        for (var step = 0; step < 200; step++)
        {
            history.Append(RandomBatch(random));
            retained.Add((history.Snapshot(), InputsTag(MarketDataInputEvidenceTags.Create(history.Items))));
        }

        foreach (var (snapshot, expected) in retained)
            snapshot.ToJson().Should().Be(expected);
    }

    private static string InputsTag(IReadOnlyDictionary<string, string> tags) => tags[MarketDataInputEvidenceTags.InputsTag];

    private static MarketDataInputEvidence[] RandomBatch(Random random)
    {
        var count = random.Next(0, 5);
        var batch = new MarketDataInputEvidence[count];
        for (var index = 0; index < count; index++)
            batch[index] = RandomInput(random)!; // null entries are part of the contract Freeze handles
        return batch;
    }

    // A small value space forces duplicates within and across batches; the unusual values cover
    // the normalizations Freeze applies and characters the JSON encoder escapes.
    private static MarketDataInputEvidence? RandomInput(Random random)
    {
        if (random.Next(15) == 0)
            return null;

        string?[] providers = [null, "alpaca", "Unknown", " unknown ", "stooq"];
        string?[] references = [null, "ref-1", "ref-2", "ref \"quoted\" <tag> & é", "ref-\u0001"];
        double?[] scores = [null, .5, .95, double.NaN, 1.5];
        string?[] issues = [null, "", "Existing issue."];
        DateOnly?[] dates = [null, new DateOnly(2026, 1, 2), new DateOnly(2026, 1, 9)];

        return new MarketDataInputEvidence(
            ProviderId: providers[random.Next(providers.Length)],
            EventReference: references[random.Next(references.Length)],
            ObservedAt: random.Next(2) == 0 ? null : new DateTimeOffset(2026, 1, 2 + random.Next(3), 21, 0, 0, TimeSpan.Zero),
            Repaired: random.Next(3) switch { 0 => null, 1 => true, _ => false },
            QualityScore: scores[random.Next(scores.Length)],
            QualityThreshold: random.Next(4) == 0 ? -1d : null,
            AssessmentFrom: dates[random.Next(dates.Length)],
            AssessmentTo: dates[random.Next(dates.Length)],
            EvidenceIssue: issues[random.Next(issues.Length)]);
    }
}
