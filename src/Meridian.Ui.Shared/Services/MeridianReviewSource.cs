using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Evidence;
using Microsoft.Extensions.DependencyInjection;
using static Meridian.Ui.Shared.Services.InvestmentReview.Review;

namespace Meridian.Ui.Shared.Services.InvestmentReview;

/// <summary>One reviewed supplement per revision, bound to the exact retained population.</summary>
public sealed record ReviewedTerms(string OwnerVersion, ReviewSnapshot Snapshot, HistoryWindow? History = null);

public sealed record HistoryWindow(DateOnly CompleteThrough, JsonElement Rows);

public sealed partial class MeridianReviewSource(IServiceProvider services) : IReviewSource
{
    private sealed record OwnerRead(string Id, int Revision, DateTimeOffset Known, JsonElement Evidence,
        Review Report, Func<JsonElement, JsonElement> Bind);

    public async Task<ReviewResult> ReadAsync(ReviewGrant grant, DateOnly date, DateTimeOffset cutoff, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var scope = grant.Scope;
        var owner = scope.Family switch
        {
            "E" or "F" or "K" => await HoldingAsync(grant, date, cutoff, ct).ConfigureAwait(false),
            "G" => await LoanAsync(grant, date, cutoff, ct).ConfigureAwait(false),
            "H" => await CapitalAsync(grant, date, cutoff, ct).ConfigureAwait(false),
            _ => throw new InvalidDataException()
        };
        Require(owner.Known <= cutoff && owner.Known != default && owner.Revision > 0);
        var version = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new
        {
            scope,
            grant.OwnerId,
            date,
            owner.Id,
            owner.Revision,
            owner.Known,
            owner.Evidence
        }));
        var snapshot = new ReviewSnapshot(scope, date, owner.Known, owner.Id, owner.Revision, null,
            "retained-source/1", owner.Evidence);
        var result = new ReviewResult(snapshot, cutoff, owner.Report.Lines, OwnerVersion: version);
        try
        {
            var selected = await TermsAsync(grant, date, cutoff, ct).ConfigureAwait(false);
            if (selected is not null && Sha256Digest.FixedEquals(selected.Value.Terms.OwnerVersion, version))
            {
                var terms = selected.Value.Terms.Snapshot;
                Require(terms.Known >= owner.Known);
                ValidateFacts(terms);
                var replay = new ReviewedHistory(terms, ct);
                var inputs = terms.Facts;
                if (selected.Value.Terms.History is { } history)
                {
                    Require(history.CompleteThrough == date);
                    inputs = replay.Resolve(history.Rows);
                }
                var projection = terms with { Facts = owner.Bind(inputs) };
                var calculated = Calculate(projection, ct, cutoff);
                calculated.Lines.AddRange(owner.Report.Lines);
                return result with
                {
                    Snapshot = projection with
                    {
                        Facts = JsonSerializer.SerializeToElement(new { Owner = owner.Evidence, Projection = projection.Facts, Revisions = replay.Evidence })
                    },
                    Lines = calculated.Lines,
                    DocumentId = selected.Value.Id
                };
            }
            owner.Report.State("Projection", selected is null ? "Missing reviewed terms" : "Source revision changed", owner.Id);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException or
            KeyNotFoundException or FormatException or ArgumentException or ArithmeticException or NotSupportedException or IOException)
        {
            owner.Report.State("Projection", "Disputed, unsupported or incomplete evidence", owner.Id);
        }
        return result;
    }

    private async Task<(ReviewedTerms Terms, string Id)?> TermsAsync(ReviewGrant grant, DateOnly date,
        DateTimeOffset cutoff, CancellationToken ct)
    {
        var scope = grant.Scope;
        var pins = (grant.Documents ?? []).Where(x => x.AsOf == date && x.Known <= cutoff)
            .Distinct().OrderBy(x => x.Known).ThenBy(x => x.DocumentId, StringComparer.Ordinal).ToArray();
        if (pins.Length == 0)
            return null;
        Require(pins.Length <= 16);
        var store = services.GetRequiredService<IEvidenceArtifactStore>();
        var candidates = new List<(ReviewedTerms Terms, string Id)>();
        foreach (var pin in pins)
        {
            ct.ThrowIfCancellationRequested();
            var identity = await store.TryGetVaultIdentityAsync(pin.VaultId, scope.Tenant, scope.Company, ct)
                .ConfigureAwait(false) ?? throw new InvalidDataException();
            Require(identity.TenantId == scope.Tenant && identity.Scope == scope.Company &&
                identity.VaultId == pin.VaultId && identity.RetainedAt <= pin.Known);
            var document = identity.Documents.Single(d => d.DocumentId == pin.DocumentId);
            Require(document.ReceivedAt <= pin.Known && document.ReviewerState.Status == EvidenceDocumentReviewStatusDto.Accepted &&
                document.ReviewerState.ReviewedAt == pin.Known && !string.IsNullOrWhiteSpace(document.ReviewerState.Reviewer));
            var opened = await store.TryOpenDocumentContentAsync(pin.VaultId, pin.DocumentId, scope.Tenant,
                scope.Company, ct).ConfigureAwait(false) ?? throw new InvalidDataException();
            await using var stream = opened.Content;
            Require(stream.CanSeek && stream.Length is > 0 and <= 1048576);
            var bytes = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            Require(Sha256Digest.FixedEquals(document.SourceHashSha256, Sha256Digest.Compute(bytes)));
            var terms = JsonSerializer.Deserialize<ReviewedTerms>(bytes, Json) ?? throw new InvalidDataException();
            Require(terms.Snapshot.Scope == scope && terms.Snapshot.AsOf == date && terms.Snapshot.Known != default && terms.Snapshot.Known <= pin.Known &&
                terms.Snapshot.Facts.ValueKind == JsonValueKind.Object);
            // The publisher cannot backdate the operator's knowledge before acceptance.
            candidates.Add((terms with { Snapshot = terms.Snapshot with { Known = pin.Known } }, pin.DocumentId));
        }
        var chosen = Select(candidates.Select(c => c.Terms.Snapshot).ToArray(), scope, date, cutoff);
        Require(candidates.GroupBy(c => c.Terms.Snapshot.Revision)
            .All(g => g.Select(c => JsonSerializer.Serialize(c.Terms)).Distinct().Count() == 1));
        return candidates.First(c => c.Terms.Snapshot.Revision == chosen.Revision);
    }
}
