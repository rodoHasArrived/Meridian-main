using Meridian.Identity.Auth;
using Meridian.FSharp.Operations;

namespace Meridian.Ui.Shared.Services;

public enum SensitiveActionType
{
    RuleEdit,
    BreakClosure,
    PaymentRelease,
    OverrideApproval
}

public sealed record AccessContext(
    string Actor,
    UserRole Role,
    string Team,
    string Entity,
    string SourceIp,
    string DeviceId,
    string CorrelationId,
    bool MfaSatisfied,
    IReadOnlyCollection<string>? SecondaryApprovers = null);

public sealed record PolicyDecision(bool Allowed, string Reason, bool RequiresDualApproval, bool RequiresPrivilegedRole, bool RequiresMfa);

/// <summary>
/// Evaluates sensitive-action policy requirements from the actor, role, MFA, and approval context.
/// </summary>
public sealed class SensitiveActionPolicyEngine
{
    public PolicyDecision Evaluate(SensitiveActionType action, AccessContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var decision = SensitiveActionPolicyInterop.Evaluate(new SensitiveActionPolicyInput
        {
            Action = action.ToString(),
            Actor = context.Actor,
            Role = context.Role,
            Team = context.Team,
            MfaSatisfied = context.MfaSatisfied,
            SecondaryApprovers = context.SecondaryApprovers?.ToArray() ?? []
        });

        return new PolicyDecision(
            decision.Allowed,
            decision.Reason,
            decision.RequiresDualApproval,
            decision.RequiresPrivilegedRole,
            decision.RequiresMfa);
    }
}
