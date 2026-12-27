using FluentAssertions;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Integration.EndpointTests;

public sealed class SensitiveActionGovernanceTests
{
    [Fact]
    public void Evaluate_PaymentRelease_RequiresDualApprovalAndMfa()
    {
        var engine = new SensitiveActionPolicyEngine();
        var context = new AccessContext(
            "alice",
            UserRole.Accounting,
            "fund-ops",
            "fund-a",
            "10.0.0.1",
            "device-1",
            "corr-1",
            false,
            ["bob"]);

        var denied = engine.Evaluate(SensitiveActionType.PaymentRelease, context);
        denied.Allowed.Should().BeFalse();

        var allowed = engine.Evaluate(SensitiveActionType.PaymentRelease, context with { MfaSatisfied = true });
        allowed.Allowed.Should().BeTrue();
    }
}
