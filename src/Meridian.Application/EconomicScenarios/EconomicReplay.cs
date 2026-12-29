using System.Globalization;
using Meridian.Contracts.Integrity;
using System.Text.Json;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.EconomicScenarios;
using Meridian.Contracts.SecurityMaster;
using Meridian.Instruments.AssetOperations;

namespace Meridian.Application.EconomicScenarios;

/// <summary>Offline, single-day USD comparisons. No store, provider or command dependencies.</summary>
public static class EconomicReplay
{
    public const string Version = "cash-delivery-v1/" + PortfolioCashLadderEngine.EngineVersion;

    public static EconomicComparison Compare(EconomicCase input)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.First);
        ArgumentNullException.ThrowIfNull(input.Second);
        // The source ID defines the direction of the delta, independent of arrival order.
        var c = string.CompareOrdinal(input.First.Source, input.Second.Source) <= 0
            ? input : input with { First = input.Second, Second = input.First };
        var digest = Digest(c);
        var blocker = Validate(c);
        if (blocker != null)
            return new(Version, digest, c, null, null, blocker);

        try
        {
            return ProjectBoth(c, digest);
        }
        catch (OverflowException)
        {
            return new(Version, digest, c, null, null, "Amount exceeds decimal precision.");
        }
    }

    private static EconomicComparison ProjectBoth(EconomicCase c, string digest)
    {
        var a = Project(c, c.First);
        var b = Project(c, c.Second);
        return a == null || b == null
            ? new(Version, digest, c, null, null, "Returns require verified release timing.")
            : new(Version, digest, c, a, b, null);
    }

    private static string? Validate(EconomicCase c)
    {
        if (new[] { c.Id, c.Scope, c.Account, c.NettingSet, c.Security, c.TermsVersion,
            c.DecisionId, c.First.Source, c.Second.Source }.Any(string.IsNullOrWhiteSpace) ||
            c.First.Source == c.Second.Source)
            return "Missing identity or duplicate mark source.";
        if (c.CoverageBlocker != null)
            return "Incomplete coverage: " + c.CoverageBlocker;
        if (c.AvailableCash == null)
            return "Missing unrestricted cash.";
        if (c.Cutoff == default || c.Deadline < c.Cutoff || c.Cutoff.UtcDateTime.Date != c.Deadline.UtcDateTime.Date ||
            c.First.EffectiveAt != c.Second.EffectiveAt ||
            new[] { c.First, c.Second }.Any(m => m.RecordedAt > c.Cutoff || m.EffectiveAt > m.RecordedAt ||
                m.EffectiveAt.UtcDateTime.Date != c.Cutoff.UtcDateTime.Date))
            return "Requires same-day, contemporaneous marks known at the decision cutoff.";
        if (c.Face <= 0 || c.First.Price <= 0 || c.Second.Price <= 0 || c.Posted < 0 || c.Reserve < 0 ||
            c.Threshold < 0 || c.MinimumTransfer < 0 || c.Rounding < 0 || c.AnnualRate < 0 || c.FundingDays <= 0)
            return "Invalid amount, rate or duration.";
        return null;
    }

    private static MarkProjection? Project(EconomicCase c, CandidateMark mark)
    {
        var exposure = c.Face * mark.Price / 100m;
        var raw = OtcExposureRules.CreditSupportAmount(exposure, 0, 0, c.Threshold) - c.Posted;
        if (exposure == 0)
            throw new OverflowException();
        var movement = OtcExposureRules.Movement(Math.Max(raw, 0), Math.Max(-raw, 0), c.MinimumTransfer, c.Rounding,
            OtcMovementParty.Fund, OtcMovementParty.Counterparty, "USD");
        if (movement?.Kind == OtcMovementKind.Return)
            return null;
        var delivery = movement?.Amount ?? 0;
        // Start the ladder immediately after delivery. A pledge is not an investor redemption.
        var balance = new PortfolioCashBalanceDto(c.Account, c.Account, c.AvailableCash!.Value - delivery,
            "USD", "Hypothetical", null);
        var ladder = PortfolioCashLadderEngine.Build(new PortfolioCashLadderInputs(
            DateOnly.FromDateTime(c.Cutoff.UtcDateTime), 1, "USD", [], [balance], [], c.Reserve, 1)
        { GeneratedAt = c.Cutoff });
        if (!ladder.IsDecisionReady || ladder.Buckets.Count == 0)
            throw new InvalidOperationException("Blocked cash ladder: " + string.Join(", ", ladder.BlockingReasons));
        var cash = ladder.Buckets[0].CumulativeCash;
        var gap = Math.Max(0, c.Reserve - cash);
        return new(mark.Source, exposure, raw, delivery, cash, gap,
            gap == 0 ? 0 : gap * c.AnnualRate * c.FundingDays / 360m);
    }

    public static decimal? InterestError(EconomicCase input, SettlementEvidence actual)
    {
        var result = Compare(input);
        if (result.Blocker != null || actual.Digest != result.Digest || actual.Scope != input.Scope ||
            string.IsNullOrWhiteSpace(actual.Transaction) || actual.ChosenAt < input.Cutoff ||
            actual.ChosenAt > input.Deadline || actual.SettledAt < actual.ChosenAt || actual.InterestPaid < 0)
            throw new ArgumentException("Settlement does not match a valid decision.", nameof(actual));
        var selected = new[] { result.First!, result.Second! }.Single(m => m.Source == actual.SelectedSource);
        return actual.InterestPaid - selected.EstimatedInterest;
    }

    private static string Digest(EconomicCase c)
    {
        static string? Amount(decimal? value) => value?.ToString("G29", CultureInfo.InvariantCulture);
        static object Mark(CandidateMark m) => new
        {
            m.Source,
            Price = Amount(m.Price),
            Effective = m.EffectiveAt.UtcTicks,
            Recorded = m.RecordedAt.UtcTicks
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version,
            c.Id,
            c.Scope,
            c.Account,
            c.NettingSet,
            c.Security,
            c.TermsVersion,
            c.DecisionId,
            Cutoff = c.Cutoff.UtcTicks,
            Deadline = c.Deadline.UtcTicks,
            c.Mandatory,
            First = Mark(c.First),
            Second = Mark(c.Second),
            Face = Amount(c.Face),
            Threshold = Amount(c.Threshold),
            Minimum = Amount(c.MinimumTransfer),
            Rounding = Amount(c.Rounding),
            Posted = Amount(c.Posted),
            Cash = Amount(c.AvailableCash),
            Reserve = Amount(c.Reserve),
            Rate = Amount(c.AnnualRate),
            c.FundingDays,
            c.CoverageBlocker
        });
        return Sha256Digest.Compute(bytes);
    }
}
