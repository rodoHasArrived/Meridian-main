using Meridian.FinancialOperations.OperationsContinuity;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Isolates workbench state-machine tests from accounting. Their workflow fixture id represents
/// the prepared review. SecurityDraftReviewPostgresTests exercises real, distinct close and review ids.
/// </summary>
internal static class SecurityMasterTestReviewGate
{
    internal static IOperationsContinuityWorkflowService Create()
    {
        var gate = Substitute.For<IOperationsContinuityWorkflowService>();
        gate.StartDraftReviewAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => new SecurityMasterDraftReviewBinding(call.ArgAt<Guid>(0), call.ArgAt<long>(1)));
        gate.VerifyDraftReviewAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(true);
        return gate;
    }
}
