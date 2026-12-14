using Meridian.Contracts.Ledger;
using Meridian.Identity.Auth;
using Meridian.Reporting;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class FundStructureEndpoints
{
    /// <summary>
    /// Attaches certified Partners' Capital amounts, with Number Passport references, to the capital-account
    /// workbench. Only a released governed run that the caller can read, whose certified checkpoint matches
    /// the retained source, is used. Any failure leaves the workbench unchanged: no figure is shown as proven.
    /// </summary>
    internal static async Task<CapitalAccountWorkbenchDto> AttachCertifiedCapitalAmountsAsync(
        CapitalAccountWorkbenchDto workbench, HttpContext context)
    {
        if (workbench.LedgerBookId is not { } bookId || workbench.InvestorAccounts.Count == 0
            || !EndpointAuthorization.HasAnyPermission(context, UserPermission.ViewLedgerReports,
                UserPermission.ManageLedgerReports, UserPermission.ManageDirectLending, UserPermission.AdminMaintenance)
            || context.RequestServices.GetService<CapitalAccountCertifiedAmountResolver>() is not { } resolver
            || context.RequestServices.GetService<IReportingGovernanceEndpointCoordinator>() is not { } coordinator
            || !TryResolveReportingGovernanceCaller(context, out var caller, out _))
            return workbench;

        CertifiedCapitalAmounts? certified;
        try
        {
            certified = await resolver.ResolveAsync(workbench.FundProfileId, bookId, BuildReportAccessQueryContext(context),
                async (manifest, ct) =>
                {
                    try
                    {
                        var run = await coordinator.GetAsync(manifest.RunId, caller!, ct).ConfigureAwait(false);
                        return run.GovernanceState == GovernedReportingState.Released
                            && run.Snapshot.SourceCheckpointHash == manifest.AuthoritativeSource?.CheckpointHash;
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        return false;
                    }
                }, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ReportingGovernanceException or KeyNotFoundException
            or InvalidDataException or InvalidOperationException or NotSupportedException)
        {
            return workbench;
        }
        if (certified is null)
            return workbench;

        return workbench with
        {
            CertifiedCapitalRunId = certified.RunId,
            CertifiedCapitalAsOf = certified.CutoffUtc is { } cutoff ? DateOnly.FromDateTime(cutoff.UtcDateTime) : null,
            InvestorAccounts = workbench.InvestorAccounts.Select(account => account with
            {
                CertifiedCapitalAmounts = account.InvestorId is { } investor
                    && certified.ByInvestor.TryGetValue(investor, out var investorAmounts)
                        ? investorAmounts.Select(amount => amount with { ProofAvailable = true }).ToArray()
                        : []
            }).ToArray()
        };
    }
}
