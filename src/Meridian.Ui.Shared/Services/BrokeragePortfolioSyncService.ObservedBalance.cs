using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Reconciliation;
using Meridian.Storage.Archival;

namespace Meridian.Ui.Shared.Services;

/// <summary>The observation or the account changed, so the operator has to review it again.</summary>
public sealed class ObservedBalanceReviewException(string message) : InvalidOperationException(message);

// A read-only observation stays out of totals until an operator accepts that one observation. Accepting
// records a balance only: no activity, lot, journal or accounting evidence.
public sealed partial class BrokeragePortfolioSyncService
{
    // The same age at which a counted balance is flagged as stale. An older one would enter the total already flagged.
    private const int ObservationAgeLimitDays = 2;

    // The check and the write run one at a time, so two accepts cannot both record the observation.
    private readonly SemaphoreSlim _acceptObservation = new(1, 1);

    /// <summary>Returns null when the account has no read-only observation for this tenant and company.</summary>
    public async Task<ObservedBalanceReviewDto?> ReviewObservedBalanceAsync(
        Guid fundAccountId, string? tenantId, string? companyId, string? actor, CancellationToken ct = default)
        => (await ReadObservationReviewAsync(fundAccountId, tenantId, companyId, actor, ct).ConfigureAwait(false))?.View;

    public async Task<ObservedBalanceReviewDto?> AcceptObservedBalanceAsync(
        Guid fundAccountId, string? tenantId, string? companyId, string reviewToken, string actor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        await _acceptObservation.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await ReadObservationReviewAsync(fundAccountId, tenantId, companyId, actor, ct).ConfigureAwait(false) is not { } review)
                return null;
            var view = review.View;
            if (view.Status == ObservedBalanceReviewStatus.Accepted)
                return view;
            if (view.Status == ObservedBalanceReviewStatus.Refused)
                throw new ObservedBalanceReviewException(string.Join(" ", view.Refusals));
            if (!string.Equals(view.ReviewToken, reviewToken, StringComparison.Ordinal))
                throw new ObservedBalanceReviewException("A newer read or balance arrived after this review. Review it again before accepting.");

            // The balance store does not return who recorded a row, so the reviewer is kept beside the evidence.
            // It is written first: without the balance it accepts nothing, and a retry replaces it.
            await AtomicFileWriter.WriteAsync(ObservationReviewPath(fundAccountId, review.Digest),
                JsonSerializer.Serialize(new ObservationReviewRecord(fundAccountId, review.Digest, actor, _timeProvider.GetUtcNow()), JsonOptions),
                ct).ConfigureAwait(false);
            if (!await RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
                    fundAccountId, view.AsOfDate, view.Currency, view.Cash!.Value, ObservedBalanceSource.For(view.ProviderId), actor,
                    SecuritiesMarketValue: view.Securities, ExternalReference: review.Digest), ct).ConfigureAwait(false))
                throw new ObservedBalanceReviewException("This host keeps no account balances, so nothing was accepted.");
            return (await ReadObservationReviewAsync(fundAccountId, tenantId, companyId, actor, ct).ConfigureAwait(false))?.View;
        }
        finally
        {
            _acceptObservation.Release();
        }
    }

    private async Task<ObservationReview?> ReadObservationReviewAsync(
        Guid fundAccountId, string? tenantId, string? companyId, string? actor, CancellationToken ct)
    {
        if (await LoadProjectionAsync(fundAccountId, ct, tenantId, companyId).ConfigureAwait(false) is not
            { Status.ComparisonAsOf: not null, AmountPassportSnapshot: { ComparisonOnly: true } passport } projection
            || !ConsistentComparison(projection)
            || await ResolveFundAccountAsync(fundAccountId, ct).ConfigureAwait(false) is not { } account)
            return null;

        // The figures come from the retained read itself, so what is accepted can always be shown again.
        var raw = await ReadObservationAsync(fundAccountId, passport.ContentHash, ct).ConfigureAwait(false);
        var link = projection.Link;
        var now = _timeProvider.GetUtcNow();
        var asOf = DateOnly.FromDateTime(passport.AsOf.UtcDateTime);
        var refusals = new List<string>();
        var cautions = new List<string>();
        decimal? cash = null, securities = null, total = null;
        IReadOnlyList<ObservedPositionDto> positions = [];
        if (raw?.Portfolio is not { } portfolio || raw.LinkId != link.LinkId || raw.ProviderId != link.ProviderId
            || raw.ExternalAccountId != link.ExternalAccountId || portfolio.RetrievedAt != passport.AsOf)
        {
            refusals.Add("The retained read could not be verified. Sync the account again.");
        }
        else
        {
            cash = portfolio.Balance.ReportedCash;
            total = portfolio.Balance.ReportedEquity;
            securities = total - cash;
            var currency = portfolio.Balance.ReportedCurrency;
            positions = [.. portfolio.Positions.OrderBy(static row => row.Symbol, StringComparer.OrdinalIgnoreCase)
                .Select(row => new ObservedPositionDto(row.Symbol, row.Quantity,
                    SameUnit(row.Currency, currency) ? row.ReportedMarketValue : null))];

            if (currency is null)
                refusals.Add("The provider did not state the currency.");
            else if (!SameUnit(currency, account.BaseCurrency))
                refusals.Add($"The balance is in {currency} and the account is in {account.BaseCurrency}. Amounts are not converted.");
            if (currency is not null && cash is null)
                refusals.Add("The provider did not report cash.");
            if (currency is not null && total is null)
                refusals.Add("The provider did not report the account's total value.");

            var unvalued = positions.Count(static row => row.MarketValue is null);
            if (unvalued > 0)
                cautions.Add($"{unvalued} position(s) have no value in {account.BaseCurrency}. The total is the provider's own and may include them.");
            var difference = securities - positions.Sum(static row => row.MarketValue ?? 0m);
            if (difference is { } unexplained && Math.Abs(unexplained) > (unvalued == 0 ? 0.01m * positions.Count : 0m))
                cautions.Add(string.Create(CultureInfo.InvariantCulture,
                    $"The listed positions leave {unexplained:#,##0.00} {account.BaseCurrency} of the securities value unexplained. It will show as its own line in holdings."));
        }

        if (account.AccountType == AccountTypeDto.Bank)
            refusals.Add("This step is for accounts that hold securities.");
        if (string.Equals(link.Environment?.Trim(), "paper", StringComparison.OrdinalIgnoreCase))
            refusals.Add("Paper money is never part of a total.");
        if (SnapshotAgeStatus(now - passport.AsOf) == "blocked")
            refusals.Add("The provider dates this read in the future, so its age cannot be trusted.");
        else if (asOf < DateOnly.FromDateTime(now.UtcDateTime).AddDays(-ObservationAgeLimitDays))
            refusals.Add($"This read describes {asOf:yyyy-MM-dd}, which is more than {ObservationAgeLimitDays} days ago. Sync the account again. If the date does not change, the provider itself has no newer data.");

        var latest = await GetLatestBalanceSnapshotAsync(fundAccountId, ct).ConfigureAwait(false);
        var source = ObservedBalanceSource.For(link.ProviderId);
        var recorded = (await GetBalanceHistoryAsync(fundAccountId, asOf, asOf, ct).ConfigureAwait(false))
            .FirstOrDefault(row => row.Source == source && row.ExternalReference == passport.ContentHash);
        var status = recorded is not null ? ObservedBalanceReviewStatus.Accepted
            : refusals.Count > 0 ? ObservedBalanceReviewStatus.Refused : ObservedBalanceReviewStatus.Ready;
        var ready = status == ObservedBalanceReviewStatus.Ready;
        if (ready && latest is not null)
        {
            if (latest.AsOfDate > asOf)
                cautions.Add("The account already has a newer balance, so this adds history and does not change the current total.");
            else if (latest.AsOfDate == asOf)
                cautions.Add("The account already has a balance for this date. Accepting replaces it as the current balance; the earlier one is kept.");
        }

        var current = latest is null ? null : new StatementHoldingCurrentBalanceDto(latest.AsOfDate, latest.Source, latest.Currency,
            latest.CashBalance + (latest.SecuritiesMarketValue ?? 0m) + (latest.AccruedInterest ?? 0m) + (latest.PendingSettlement ?? 0m));
        var becomesCurrent = ready && (latest is null || asOf >= latest.AsOfDate);
        var review = recorded is null ? null : await ReadObservationReviewRecordAsync(fundAccountId, passport.ContentHash, ct).ConfigureAwait(false);
        var reviewer = recorded is null ? actor : review?.AcceptedBy;
        return new(passport.ContentHash, new ObservedBalanceReviewDto(
            fundAccountId, account.DisplayName, link.ProviderId, status, account.BaseCurrency, passport.AsOf, asOf,
            cash, securities, total, positions, recorded is null ? refusals : [], cautions, current,
            becomesCurrent && (current is null || SameUnit(current.Currency, account.BaseCurrency)) ? total - (current?.Total ?? 0m) : null,
            becomesCurrent,
            reviewer is null ? "The name of the reviewer could not be read."
                : string.Equals(reviewer, link.LinkedBy, StringComparison.OrdinalIgnoreCase)
                    ? "Self-attested: the person who linked the account also accepts its balance. Not independently reviewed."
                    : "One person accepts this balance. It has not been checked against a statement.",
            ready ? Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
            {
                fundAccountId,
                passport.ContentHash,
                account.BaseCurrency,
                asOf,
                cash,
                total,
                Current = latest?.SnapshotId
            })) : null,
            review?.AcceptedBy, recorded is null ? null : review?.AcceptedAtUtc ?? recorded.RecordedAt));
    }

    /// <summary>The retained read with this checksum, or null when it is missing, altered or not a read-only observation.</summary>
    private async Task<BrokerageRawSyncSnapshot?> ReadObservationAsync(Guid fundAccountId, string? digest, CancellationToken ct)
    {
        var directory = Path.Combine(_options.RootDirectory, "raw", "scoped", fundAccountId.ToString("N"));
        // The reference can come from a stored balance, so it is checked before it becomes part of a file name.
        if (!Sha256Digest.IsCanonical(digest) || !Directory.Exists(directory)
            || Directory.EnumerateFiles(directory, $"*-{digest}.json").FirstOrDefault() is not { } path)
            return null;
        var raw = await ReadRetainedSnapshotAsync(path, digest, ct).ConfigureAwait(false);
        return raw is { Portfolio.ComparisonOnly: true } && raw.PassportScope?.AccountId == fundAccountId.ToString("D") ? raw : null;
    }

    private string ObservationReviewPath(Guid fundAccountId, string digest)
        => Path.Combine(_options.RootDirectory, "observation-reviews", fundAccountId.ToString("N"), $"{digest}.json");

    private async Task<ObservationReviewRecord?> ReadObservationReviewRecordAsync(Guid fundAccountId, string digest, CancellationToken ct)
    {
        try
        {
            var record = JsonSerializer.Deserialize<ObservationReviewRecord>(
                await File.ReadAllTextAsync(ObservationReviewPath(fundAccountId, digest), ct).ConfigureAwait(false), JsonOptions);
            return record?.FundAccountId == fundAccountId && record.Observation == digest ? record : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null;
        }
    }

    private sealed record ObservationReview(string Digest, ObservedBalanceReviewDto View);

    private sealed record ObservationReviewRecord(Guid FundAccountId, string Observation, string AcceptedBy, DateTimeOffset AcceptedAtUtc);
}
