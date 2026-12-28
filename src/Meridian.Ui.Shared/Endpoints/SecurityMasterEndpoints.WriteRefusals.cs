using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using AppSecurityMaster = Meridian.Application.SecurityMaster;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class SecurityMasterEndpoints
{
    /// <summary>
    /// Answers a refused create or term amendment with 400 and the reason as the Problem Details
    /// detail (the term-block route's shape) and declares the 400. A direct amendment the service
    /// refuses under <c>RequireGovernedTermAmendments</c>
    /// (<see cref="AppSecurityMaster.GovernedTermAmendmentRequiredException"/>) answers 403 with the same
    /// title and guidance as the routes' own early check, and a create refused because it needs approval
    /// (<see cref="AppSecurityMaster.GovernedCreationRequiredException"/>) also answers 403. The
    /// filter is applied per route, never to the group, so read routes and deactivate are unaffected.
    /// </summary>
    private static RouteHandlerBuilder AnswerWriteRefusalsWith400(this RouteHandlerBuilder builder)
    {
        builder.AddEndpointFilter(static async (invocation, next) =>
        {
            try
            {
                return await next(invocation).ConfigureAwait(false);
            }
            catch (AppSecurityMaster.GovernedTermAmendmentRequiredException ex)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status403Forbidden,
                    title: ex.Title,
                    detail: ex.Detail);
            }
            catch (AppSecurityMaster.GovernedCreationRequiredException)
            {
                // The profile became Institutional after the route's own check.
                return GovernedCreationRequired();
            }
            catch (AppSecurityMaster.SecurityMasterWriteRefusedException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }
            catch (AppSecurityMaster.SecurityMasterAmendmentHeldException ex)
            {
                // Review A2: nothing was applied; the request is retained for governed replay.
                return Results.Problem(
                    ex.Message,
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Amendment held for review",
                    extensions: new Dictionary<string, object?>
                    {
                        ["heldAmendmentId"] = ex.HeldAmendmentId,
                        ["dominatedFieldPaths"] = ex.DominatedFieldPaths,
                    });
            }
        });
        return builder.Produces(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status409Conflict);
    }
}
