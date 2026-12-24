using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.FundAdministration;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.Ledger;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Retained unit registers: open a class, deal, distribute, correct, state, tie out, draft journals
/// and ladder what is owed. Every route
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

        CapitalMutation(app.MapPost(UiApiRoutes.LedgerPrivateCapitalUnitRegisterJournalDrafts,
            (Guid ledgerBookId, string shareClassId, Guid activityId, PrepareFundUnitJournalsRequest request, HttpContext context) =>
                ExecuteUnitRegisterAsync<FundUnitJournalIntakeService>(context, ledgerBookId, async (scope, service, actor) =>
                {
                    await VerifyUnitRegisterEvidenceAsync(context, scope, request.EvidenceLinks).ConfigureAwait(false);
                    var activity = (await context.RequestServices.GetRequiredService<FundUnitRegisterService>().GetAsync(scope, shareClassId, DateOnly.MaxValue, ct: context.RequestAborted)
                        .ConfigureAwait(false)).Activities.SingleOrDefault(item => item.ActivityId == activityId) ?? throw new KeyNotFoundException();
                    await VerifyPrivateCapitalPeriodAsync(context, scope, request.PeriodId, activity.EffectiveDate).ConfigureAwait(false);
                    return Results.Json(await service.PrepareAsync(scope, shareClassId, activityId, request, actor, context.RequestAborted).ConfigureAwait(false), json);
                }))
            .WithName("PrepareFundUnitRegisterJournals").Produces<FundUnitJournalIntakeResult>());

        CapitalMutation(app.MapPost(UiApiRoutes.LedgerPrivateCapitalUnitRegisterPaymentDrafts,
            (Guid ledgerBookId, string shareClassId, PrepareFundUnitPaymentRequest request, HttpContext context) =>
                ExecuteUnitRegisterAsync<FundUnitJournalIntakeService>(context, ledgerBookId, async (scope, service, actor) =>
                {
                    // A payment always needs its own accepted bank evidence; the declaration does not show it was paid.
                    await VerifyPrivateCapitalEvidenceAsync(context, scope, request.EvidenceLinks).ConfigureAwait(false);
                    await VerifyPrivateCapitalPeriodAsync(context, scope, request.PeriodId, request.PaymentDate).ConfigureAwait(false);
                    return Results.Json(await service.PreparePaymentAsync(scope, shareClassId, request, actor, context.RequestAborted).ConfigureAwait(false), json);
                }))
            .WithName("PrepareFundUnitRegisterPayment").Produces<FundUnitJournalIntakeResult>());

        CapitalRead(app.MapPost(UiApiRoutes.LedgerPrivateCapitalUnitRegisterLiquidity,
            (Guid ledgerBookId, FundCapitalLiquidityFromRecordsRequest request, HttpContext context) =>
                ExecuteUnitRegisterAsync<FundCapitalLiquidityService>(context, ledgerBookId, async (scope, service, _) =>
                    Results.Json(await service.BuildAsync(scope, request, context.RequestAborted).ConfigureAwait(false), json)))
            .WithName("BuildFundUnitRegisterLiquidity").Produces<FundCapitalLiquidityFromRecords>()
            .DeclareNonMutating("Ladders retained register and commitment records against the supplied bank balance; nothing is called, posted, paid or retained."));

        CapitalRead(app.MapGet(UiApiRoutes.LedgerPrivateCapitalUnitRegisterLedgerValuation,
            (Guid ledgerBookId, string shareClassId, DateOnly valuationDate, HttpContext context) =>
                ExecuteUnitRegisterAsync(context, ledgerBookId, async (scope, service, _) =>
                    Results.Json(await service.ReadLedgerValuationAsync(scope, shareClassId, valuationDate, context.RequestAborted).ConfigureAwait(false), json)))
            .WithName("GetFundUnitRegisterLedgerValuation").Produces<FundLedgerValuation>());

        CapitalRead(app.MapGet(UiApiRoutes.LedgerPrivateCapitalUnitRegisterLedgerCheck,
            (Guid ledgerBookId, decimal? tolerance, HttpContext context) =>
                ExecuteUnitRegisterAsync(context, ledgerBookId, async (scope, service, _) =>
                    Results.Json(await service.CheckLedgerValuationsAsync(scope, tolerance, context.RequestAborted).ConfigureAwait(false), json)))
            .WithName("CheckFundUnitRegisterLedgerValuations").Produces<FundLedgerValuationCheck>());

        CapitalRead(app.MapGet(UiApiRoutes.LedgerPrivateCapitalNavBridge,
            (Guid ledgerBookId, DateOnly from, DateOnly to, HttpContext context) =>
                ExecuteUnitRegisterAsync<FundNavReviewService>(context, ledgerBookId, async (scope, service, _) =>
                    Results.Json(await service.BridgeAsync(scope, from, to, context.RequestAborted).ConfigureAwait(false), json)))
            .WithName("GetFundNavBridge").Produces<NavMovementBridgeResult>());

        CapitalRead(app.MapGet(UiApiRoutes.LedgerPrivateCapitalShadowNav,
            (Guid ledgerBookId, Guid shadowLedgerBookId, DateOnly asOf, decimal? navTolerance, decimal? accountTolerance, HttpContext context) =>
                ExecuteUnitRegisterAsync<FundNavReviewService>(context, ledgerBookId, async (scope, service, _) =>
                {
                    // The shadow book is authorized under the same rules as the book it checks.
                    var (shadow, _, refusal) = await ResolvePrivateCapitalScopeAsync(context, shadowLedgerBookId).ConfigureAwait(false);
                    if (refusal is not null)
                        return refusal;
                    return Results.Json(await service.CompareShadowAsync(scope, shadow!, asOf, navTolerance ?? 0m, accountTolerance ?? 0m,
                        context.RequestAborted).ConfigureAwait(false), json);
                }))
            .WithName("CompareFundShadowNav").Produces<ShadowNavValidationReport>());
    }

    private static Task<IResult> ExecuteUnitRegisterAsync(HttpContext context, Guid bookId,
        Func<PrivateCapitalScopeDto, FundUnitRegisterService, string, Task<IResult>> execute) =>
        ExecuteUnitRegisterAsync<FundUnitRegisterService>(context, bookId, execute);

    private static Task<IResult> ExecuteUnitRegisterAsync<TService>(HttpContext context, Guid bookId,
        Func<PrivateCapitalScopeDto, TService, string, Task<IResult>> execute) where TService : class =>
        ExecuteScopedCapitalAsync<TService>(context, bookId, async (scope, service, actor) =>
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
