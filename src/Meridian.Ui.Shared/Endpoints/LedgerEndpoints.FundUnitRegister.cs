using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.Ledger;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Retained unit registers: open a class, deal, distribute, correct, state and tie out. Every route
/// resolves its tenant, legal entity, fund and currency from the selected ledger book, never the body.
/// </summary>
public static partial class LedgerEndpoints
{
    private static void MapFundUnitRegisterEndpoints(WebApplication app, JsonSerializerOptions options)
    {
        var json = new JsonSerializerOptions(options);
        json.Converters.Insert(0, new AccountOversightDecimalJsonConverter());

        CapitalRead(app.MapGet(UiApiRoutes.LedgerPrivateCapitalUnitRegisters, (Guid ledgerBookId, HttpContext context) =>
            ExecuteUnitRegisterAsync(context, ledgerBookId, async (scope, service, _) =>
                Results.Json(await service.ListAsync(scope, context.RequestAborted).ConfigureAwait(false), json)))
            .WithName("ListFundUnitRegisters").Produces<IReadOnlyList<FundUnitRegisterSummary>>());

        CapitalRead(app.MapGet(UiApiRoutes.LedgerPrivateCapitalUnitRegister,
            (Guid ledgerBookId, string shareClassId, DateOnly? asOf, DateTimeOffset? knownAt, HttpContext context) =>
                ExecuteUnitRegisterAsync(context, ledgerBookId, async (scope, service, actor) =>
                    Results.Json(ForCaller(await service.GetAsync(scope, shareClassId, asOf, knownAt, context.RequestAborted).ConfigureAwait(false), actor), json)))
            .WithName("GetFundUnitRegister").Produces<FundUnitRegisterView>());

        CapitalMutation(app.MapPost(UiApiRoutes.LedgerPrivateCapitalUnitRegisters,
            (Guid ledgerBookId, OpenFundUnitRegisterRequest request, HttpContext context) =>
                ExecuteUnitRegisterAsync(context, ledgerBookId, async (scope, service, actor) =>
                    Results.Json(ForCaller(await service.OpenAsync(scope, request, actor, context.RequestAborted).ConfigureAwait(false), actor), json,
                        statusCode: StatusCodes.Status201Created)))
            .WithName("OpenFundUnitRegister").Produces<FundUnitRegisterView>(StatusCodes.Status201Created));

        CapitalRead(app.MapPost(UiApiRoutes.LedgerPrivateCapitalUnitRegisterDealingPreview,
            (Guid ledgerBookId, string shareClassId, FundUnitRegisterDealingInput request, HttpContext context) =>
                ExecuteUnitRegisterAsync(context, ledgerBookId, async (scope, service, _) =>
                    Results.Json(await service.PreviewDealingAsync(scope, shareClassId, request, context.RequestAborted).ConfigureAwait(false), json)))
            .WithName("PreviewFundUnitRegisterDealing").Produces<FundDealingStrikeResult>()
            .DeclareNonMutating("Prices the posted orders over the units the retained register holds; nothing is proposed, dealt or posted."));

        CapitalMutation(app.MapPost(UiApiRoutes.LedgerPrivateCapitalUnitRegisterDealings,
            (Guid ledgerBookId, string shareClassId, ProposeFundUnitDealingRequest request, HttpContext context) =>
                ExecuteUnitRegisterAsync(context, ledgerBookId, async (scope, service, actor) =>
                {
                    await VerifyUnitRegisterEvidenceAsync(context, scope, request.Dealing?.EvidenceLinks).ConfigureAwait(false);
                    return Results.Json(ForCaller(await service.ProposeDealingAsync(scope, shareClassId, request, actor, context.RequestAborted).ConfigureAwait(false), actor), json);
                }))
            .WithName("ProposeFundUnitRegisterDealing").Produces<FundUnitRegisterView>());

        CapitalRead(app.MapPost(UiApiRoutes.LedgerPrivateCapitalUnitRegisterDistributionPreview,
            (Guid ledgerBookId, string shareClassId, FundUnitRegisterDistributionInput request, HttpContext context) =>
                ExecuteUnitRegisterAsync(context, ledgerBookId, async (scope, service, _) =>
                    Results.Json(await service.PreviewDistributionAsync(scope, shareClassId, request, context.RequestAborted).ConfigureAwait(false), json)))
            .WithName("PreviewFundUnitRegisterDistribution").Produces<FundUnitDistributionResult>()
            .DeclareNonMutating("Allocates the posted declaration to the retained register's holders of record; nothing is declared, posted or paid."));

        CapitalMutation(app.MapPost(UiApiRoutes.LedgerPrivateCapitalUnitRegisterDistributions,
            (Guid ledgerBookId, string shareClassId, ProposeFundUnitDistributionRequest request, HttpContext context) =>
                ExecuteUnitRegisterAsync(context, ledgerBookId, async (scope, service, actor) =>
                {
                    await VerifyUnitRegisterEvidenceAsync(context, scope, request.Distribution?.EvidenceLinks).ConfigureAwait(false);
                    return Results.Json(ForCaller(await service.ProposeDistributionAsync(scope, shareClassId, request, actor, context.RequestAborted).ConfigureAwait(false), actor), json);
                }))
            .WithName("ProposeFundUnitRegisterDistribution").Produces<FundUnitRegisterView>());

        CapitalMutation(app.MapPost(UiApiRoutes.LedgerPrivateCapitalUnitRegisterDecision,
            (Guid ledgerBookId, string shareClassId, Guid activityId, DecideFundUnitActivityRequest request, HttpContext context) =>
                ExecuteUnitRegisterAsync(context, ledgerBookId, async (scope, service, actor) =>
                    Results.Json(ForCaller(await service.DecideAsync(scope, shareClassId, activityId, request, actor, context.RequestAborted).ConfigureAwait(false), actor), json)))
            .WithName("DecideFundUnitRegisterActivity").Produces<FundUnitRegisterView>());

        CapitalMutation(app.MapPost(UiApiRoutes.LedgerPrivateCapitalUnitRegisterWithdrawal,
            (Guid ledgerBookId, string shareClassId, Guid activityId, WithdrawFundUnitActivityRequest request, HttpContext context) =>
                ExecuteUnitRegisterAsync(context, ledgerBookId, async (scope, service, actor) =>
                    Results.Json(ForCaller(await service.ProposeWithdrawalAsync(scope, shareClassId, activityId, request, actor, context.RequestAborted).ConfigureAwait(false), actor), json)))
            .WithName("ProposeFundUnitRegisterWithdrawal").Produces<FundUnitRegisterView>());

        CapitalRead(app.MapPost(UiApiRoutes.LedgerPrivateCapitalUnitRegisterStatementPreview,
            (Guid ledgerBookId, string shareClassId, FundUnitRegisterStatementInput request, HttpContext context) =>
                ExecuteUnitRegisterAsync(context, ledgerBookId, async (scope, service, _) =>
                    Results.Json(await service.PreviewStatementAsync(scope, shareClassId, request, context.RequestAborted).ConfigureAwait(false), json)))
            .WithName("PreviewFundUnitRegisterStatement").Produces<FundUnitRegisterStatementPreview>()
            .DeclareNonMutating("Builds investor capital rollforwards from the retained register; no statement is retained or published."));

        CapitalMutation(app.MapPost(UiApiRoutes.LedgerPrivateCapitalUnitRegisterStatements,
            (Guid ledgerBookId, string shareClassId, RetainFundUnitStatementRequest request, HttpContext context) =>
                ExecuteUnitRegisterAsync(context, ledgerBookId, async (scope, service, actor) =>
                    Results.Json(ForCaller(await service.RetainStatementAsync(scope, shareClassId, request, actor, context.RequestAborted).ConfigureAwait(false), actor), json)))
            .WithName("RetainFundUnitRegisterStatement").Produces<FundUnitRegisterView>());

        CapitalRead(app.MapGet(UiApiRoutes.LedgerPrivateCapitalUnitRegisterStatement,
            (Guid ledgerBookId, string shareClassId, Guid statementId, HttpContext context) =>
                ExecuteUnitRegisterAsync(context, ledgerBookId, async (scope, service, _) =>
                    await service.GetStatementAsync(scope, shareClassId, statementId, context.RequestAborted).ConfigureAwait(false) is { } comparison
                        ? Results.Json(comparison, json) : Results.NotFound()))
            .WithName("GetFundUnitRegisterStatement").Produces<FundUnitRegisterStatementComparison>());

        CapitalRead(app.MapGet(UiApiRoutes.LedgerPrivateCapitalUnitRegisterLedgerTieOut,
            (Guid ledgerBookId, string shareClassId, HttpContext context) =>
                ExecuteUnitRegisterAsync(context, ledgerBookId, async (scope, service, _) =>
                    Results.Json(await service.TieOutAsync(scope, shareClassId, context.RequestAborted).ConfigureAwait(false), json)))
            .WithName("GetFundUnitRegisterLedgerTieOut").Produces<FundUnitLedgerTieOut>());
    }

    private static Task<IResult> ExecuteUnitRegisterAsync(HttpContext context, Guid bookId,
        Func<PrivateCapitalScopeDto, FundUnitRegisterService, string, Task<IResult>> execute) =>
        ExecuteScopedCapitalAsync<FundUnitRegisterService>(context, bookId, async (scope, service, actor) =>
        {
            try
            {
                return await execute(scope, service, actor).ConfigureAwait(false);
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { error = EndpointHelpers.RefusalDetail(exception) });
            }
            catch (OverflowException)
            {
                return Results.BadRequest(new { error = "The amounts exceed the precision this register supports; nothing was recorded." });
            }
            catch (Exception exception) when (exception is InvalidDataException or JsonException)
            {
                return PrivateCapitalUnavailable("The retained unit register failed its integrity check, so it was not read or changed. Restore its records before continuing.");
            }
        });

    private static Task VerifyUnitRegisterEvidenceAsync(HttpContext context, PrivateCapitalScopeDto scope, IReadOnlyList<string>? links) =>
        links is { Count: > 0 } ? VerifyPrivateCapitalEvidenceAsync(context, scope, links) : Task.CompletedTask;

    private static FundUnitRegisterView ForCaller(FundUnitRegisterView view, string actor) => view with
    {
        Activities = view.Activities.Select(item => item.Status == FundUnitActivityStatus.Proposed
            ? item with { CallerMayApprove = FundUnitRegisterService.MayApprove(item, actor) } : item).ToArray()
    };
}
