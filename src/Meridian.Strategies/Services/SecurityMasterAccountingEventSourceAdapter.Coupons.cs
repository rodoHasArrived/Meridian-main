using System.Globalization;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Services;

internal sealed record AccountingCouponPayment(DateOnly PaymentDate, decimal Amount, IReadOnlyList<string> Evidence);
internal sealed record AccountingCouponSchedule(IReadOnlyList<AccountingCouponPayment> Payments, string? IssueCode = null, string? Reason = null);

public sealed partial class SecurityMasterAccountingEventSourceAdapter
{
    /// <summary>
    /// A reconciliation preview only. A run's month-end balance does not prove ownership
    /// of a prior coupon. Use the retained bond calculation for dates and amounts and
    /// accepted custodian holdings for the settlement face immediately before payment.
    /// </summary>
    private async Task ResolveCouponSchedulesAsync(SecurityMasterAccountingPosition[] positions,
        IReadOnlyList<SecurityMasterAccountingSecurity> securities, IReadOnlyList<SecurityAccountingTermsCoverage> coverage,
        DateOnly start, DateOnly end, DateTimeOffset knownAt, CancellationToken ct)
    {
        var byId = securities.ToDictionary(s => s.SecurityId);
        var periods = coverage.ToDictionary(c => c.SecurityId);
        var timelines = new Dictionary<Guid, IReadOnlyList<SecurityTermsValidTimeSegment>>();
        var holdings = new Dictionary<(Guid, DateOnly), AccountBondHoldingsSnapshotDto?>();
        var counts = positions.GroupBy(p => (p.SecurityId, AccountKey(p.AccountId))).ToDictionary(g => g.Key, g => g.Count());
        for (var i = 0; i < positions.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var position = positions[i];
            if (position.SecurityId is not { } id || !byId.TryGetValue(id, out var security)
                || position.IsShort || position.SourceQuantityUnit != SecurityLotUnitKind.FaceValue
                || position.SourceQuantityMultiplier != 1m || !SameCurrency(position.SourceQuantityCurrency, security.Currency)
                || security.FixedIncomeTerms is not { CouponType: "Fixed", CouponRate: > 0m, TermsAssetClass: SecurityAssetClassNames.Bond } terms)
                continue;

            AccountingCouponSchedule schedule;
            if (_bondWorkflow is null || !periods.TryGetValue(id, out var period)
                || !period.SupportsSingleTermsPreview || period.SourceVersion != security.SourceVersion)
                schedule = Unknown("A retained bond schedule and a single governing economic version are required.");
            else if (terms.RequiresFactorSchedule || terms.CurrentFactor is not (null or 1m)
                || terms.IssueDate is null || terms.MaturityDate is null || start == DateOnly.MinValue)
                schedule = Unknown("Only a dated fixed bullet with unchanged face is supported.");
            else if (counts[(id, AccountKey(position.AccountId))] != 1)
                schedule = Unverified("Multiple run positions would claim the same account coupon.");
            else
            {
                try
                {
                    schedule = await ResolveAsync(position, security, terms, period.SourceVersion!.Value).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or NotSupportedException or IOException or TimeoutException)
                {
                    schedule = Unknown($"Payment evidence could not be verified ({ex.GetType().Name}). Retry after checking the retained inputs.");
                }
            }

            positions[i] = position with { CouponSchedule = schedule };
        }

        async Task<AccountingCouponSchedule> ResolveAsync(SecurityMasterAccountingPosition position,
            SecurityMasterAccountingSecurity security, SecurityFixedIncomeTerms terms, long version)
        {
            var id = security.SecurityId;
            // The workflow pins the recorded version. An identifier change advances that without
            // asserting terms, so pin the latest version that still carries the governing economics.
            var recordedVersion = security.TermsHistory?.Intervals.LastOrDefault()?.Sources.LastOrDefault()?.RecordedStreamVersion ?? version;
            var opening = start.AddDays(-1);
            if (terms.IssueDate > opening)
                opening = terms.IssueDate.Value;
            if (opening > DateOnly.FromDateTime(knownAt.UtcDateTime))
                return Unknown("The schedule starts after the run's information cutoff.");

            async Task<BondWorkflowResult?> ProjectAsync(DateOnly settlement)
            {
                var context = new BondCalculationContext(new DateTimeOffset(settlement.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    settlement, knownAt, recordedVersion);
                var result = await _bondWorkflow!.CalculateIncomeScheduleAsync(new(id, context, position.ParAmount), settlement, ct)
                    .ConfigureAwait(false);
                return result is { IsBlocked: false, HasDetachedCoupon: false, ModelVersion: BondWorkflowModelVersions.Current }
                    && result.SecurityId == id && result.Context.SecurityVersion == recordedVersion
                    && result.Context.AsOf == context.AsOf && result.Context.KnownAt == knownAt && result.Context.SettlementDate == settlement
                    && SameCurrency(result.Currency, security.Currency) && result.OriginalFace == position.ParAmount
                    && result.CurrentFace == position.ParAmount && result.CashFlows.Count > 0
                    && result.CashFlows.Count(f => f.Principal != 0m) == 1
                    && result.CashFlows[^1].Principal == position.ParAmount
                    && result.CashFlows[^1].AccrualEnd >= terms.MaturityDate
                    && result.CashFlows.All(f => !f.IsForecast && f.IndexRatio == 1m && f.Interest >= 0m)
                    ? result : null;
            }

            var projection = await ProjectAsync(opening).ConfigureAwait(false);
            if (projection is null)
                return Unknown("The bond workflow did not verify a complete, non-detached fixed bullet schedule at the run cutoff.");

            var due = projection.CashFlows.Where(f => f.PaymentDate >= start && f.PaymentDate < end && f.Interest > 0m).ToArray();
            if (due.Length == 0)
                return new([]);
            // A January payment can have earned interest since the previous July. Single
            // terms for January alone cannot authorize applying January's rate to that period.
            if (_validTime is null || security.TermsHistory?.Intervals.LastOrDefault()?.Sources.LastOrDefault() is not { } governing
                || due.Any(row => row.AccrualStart >= row.AccrualEnd || row.AccrualStart >= row.PaymentDate))
                return Unknown("A dated earning period and governing coupon terms are required.");
            if (!timelines.TryGetValue(id, out var timeline))
            {
                timeline = await _validTime.GetTimelineAsync(id, knownAt, ct).ConfigureAwait(false);
                timelines.Add(id, timeline);
            }

            static DateTimeOffset Midnight(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var throughPayment = Midnight(due.Max(row => row.PaymentDate)).AddTicks(1);
            var accrualEnd = Midnight(due.Max(row => row.AccrualEnd));
            var earned = AccountingTermsHistory.Build(id, timeline, Midnight(due.Min(row => row.AccrualStart)),
                accrualEnd > throughPayment ? accrualEnd : throughPayment);
            if (earned.Validity is null || earned.Change == AccrualChangeKind.IncompleteCoverage || earned.Intervals.Count != 1
                || governing.RecordedAt > knownAt || governing.StreamVersion != version
                || earned.Intervals[0].Sources.Any(source => source.RecordedAt > knownAt
                    || source.StreamVersion != source.Definition.Version
                    || !SecurityTermsValidTime.EconomicallyEqual(source.Definition, governing.Definition)))
                return Unknown("The full coupon earning period through payment requires continuous, economically equivalent terms at the run cutoff.");
            var versions = earned.Intervals[0].Sources.Select(source => source.StreamVersion).Append(version).Append(recordedVersion).Distinct()
                .Select(v => string.Create(CultureInfo.InvariantCulture, $"security-master:{id:D}:v{v}")).ToArray();

            if (_holdings is null || !Guid.TryParse(position.AccountId, out var account) || account == Guid.Empty)
                return Unverified("Coupon payment dates are known, but accepted account holdings are unavailable.");

            var payments = new List<AccountingCouponPayment>();
            foreach (var group in due.GroupBy(f => f.PaymentDate))
            {
                var date = group.Key;
                if (date > DateOnly.FromDateTime(knownAt.UtcDateTime))
                    return Unverified($"Payment on {date:yyyy-MM-dd} is after the run's information cutoff.");
                var settlement = date.AddDays(-1);
                if (!holdings.TryGetValue((account, settlement), out var snapshot))
                {
                    snapshot = await _holdings.GetHoldingsAsync(account, settlement, knownAt, ct).ConfigureAwait(false);
                    holdings[(account, settlement)] = snapshot;
                }

                if (snapshot is null || snapshot.AsOfDate != settlement || snapshot.AccountId != account
                    || snapshot.BatchId == Guid.Empty || string.IsNullOrWhiteSpace(snapshot.SourceContentHash))
                    return Unverified($"An accepted holding on {settlement:yyyy-MM-dd} is required for the {date:yyyy-MM-dd} coupon.");
                var lines = snapshot.Positions.Where(row => row.SecurityId == id).ToArray();
                if (lines.Length == 0 || lines.Any(row => row.AccountId != account || row.BatchId != snapshot.BatchId
                    || row.AsOfDate != settlement || row.IsShort || !SameCurrency(row.Currency, security.Currency)
                    || row.Bond is not { OriginalFace: > 0m, PrincipalFactor: 1m, InflationRatio: 1m }
                    || row.Bond.CurrentFace != row.Bond.OriginalFace)
                    || lines.Sum(row => row.Bond!.CurrentFace) != position.ParAmount)
                    return Unverified($"The accepted face, currency or direction on {settlement:yyyy-MM-dd} does not match the run.");

                // Ask the same model at the observed settlement date. An ex-coupon window
                // may have begun since the opening calculation. Never guess detached rights.
                var holder = opening == settlement ? projection : await ProjectAsync(settlement).ConfigureAwait(false);
                var amount = group.Sum(row => row.Interest);
                if (holder is null || holder.CashFlows.Where(row => row.PaymentDate == date).Sum(row => row.Interest) != amount)
                    return Unverified($"Cannot confirm the holder's right to the {date:yyyy-MM-dd} payment at the observed settlement date.");

                payments.Add(new(date, amount,
                [
                    .. versions,
                    string.Create(CultureInfo.InvariantCulture, $"bond-workflow:{holder.ModelVersion}:{settlement:yyyy-MM-dd}:{knownAt:O}"),
                    $"custodian:{snapshot.BatchId:D}:{snapshot.SourceContentHash}"
                ]));
            }
            return new(payments);
        }

        static bool SameCurrency(string? a, string b) => !string.IsNullOrWhiteSpace(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        static AccountingCouponSchedule Unknown(string reason) => new([], "SM_COUPON_SCHEDULE_UNAVAILABLE", reason);
        static AccountingCouponSchedule Unverified(string reason) => new([], "SM_COUPON_ENTITLEMENT_UNVERIFIED", reason);
    }
}
