using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// The single end-of-day margin certification rule. <see cref="MarginControlCenterReadService"/>
/// publishes its result on every account so workstations can explain a blocked certification before
/// the operator writes a note, and <see cref="MarginControlCenterReadService.CertifyAsync"/> enforces
/// the same result, so the preview and the command cannot disagree.
/// </summary>
public static class MarginCertificationReadiness
{
    /// <summary>
    /// Evaluates the prerequisites in a fixed order and reports the first one that blocks
    /// certification. The order matches the refusals the certification command has always returned.
    /// </summary>
    public static MarginCertificationReadinessDto Evaluate(MarginControlAccountDto account)
    {
        ArgumentNullException.ThrowIfNull(account);

        if (account.CertificationState == "Certified")
        {
            return Blocked(
                MarginCertificationReadinessCodes.AlreadyCertified,
                "This end-of-day snapshot is already certified; the original certification is retained.",
                "No action is needed. A newer provider statement creates a new snapshot to certify.");
        }

        if (account.SnapshotPhase != "EndOfDay")
        {
            return Blocked(
                MarginCertificationReadinessCodes.IntradayProvisional,
                "Intraday snapshots are provisional and cannot be certified as end of day.",
                "Import the provider's end-of-day statement for this account, then certify that snapshot.");
        }

        if (account.CertificationState == "StaleEvidence")
        {
            return Blocked(
                MarginCertificationReadinessCodes.StaleEvidence,
                "The margin snapshot is stale; fetch current provider evidence before certification.",
                "Fetch a provider statement dated within the 72-hour certification window.");
        }

        if (account.ActivityComplete == false)
        {
            return Blocked(
                MarginCertificationReadinessCodes.IncompleteActivity,
                "The activity cursor is incomplete; fetch the account again before certification.",
                "Fetch the account again so provider activity paging completes.");
        }

        if (account.RiskLevel == "Critical")
        {
            return Blocked(
                MarginCertificationReadinessCodes.CriticalProviderCondition,
                "Critical provider margin conditions must be resolved before certification.",
                "Confirm the broker restriction or margin deficit with the provider, then import evidence that shows it resolved.");
        }

        return new MarginCertificationReadinessDto(
            CanCertify: true,
            Code: MarginCertificationReadinessCodes.Ready,
            Reason: "This end-of-day snapshot meets every certification prerequisite.",
            NextStep: "Review the provider-versus-shadow variance and restrictions, then certify with a note describing the evidence reviewed.");
    }

    private static MarginCertificationReadinessDto Blocked(string code, string reason, string nextStep)
        => new(CanCertify: false, Code: code, Reason: reason, NextStep: nextStep);
}
