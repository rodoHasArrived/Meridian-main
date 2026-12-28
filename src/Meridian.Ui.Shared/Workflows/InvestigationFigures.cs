using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Workflows;

/// <summary>What reading a kept figure's source returned now.</summary>
/// <param name="Outcome">Whether the source was read.</param>
/// <param name="Current">The amount and its address, when it was read.</param>
/// <param name="Label">The figure's name at its source.</param>
/// <param name="Note">Something the operator should know about the reading.</param>
/// <param name="NotComparable">Set when the source was read but no amount there can stand against the kept one.</param>
public readonly record struct InvestigationFigureRead(
    InvestigationRecordReadOutcome Outcome,
    AmountPassportReferenceDto? Current = null,
    string? Label = null,
    string? Note = null,
    bool NotComparable = false);

/// <summary>
/// Reads the figures an operator keeps with an investigation. A trial-balance row, a posted ledger line
/// and a retained report amount each have an address on this host. Those addresses are immutable, so a
/// change shows only where the source moves on: the check reads the trial-balance row over every journal
/// posted so far, and follows a report to its released restatement. A posted line is read again as it is.
/// Every read uses the amount passport's own permission and scope rules.
/// </summary>
public static class InvestigationFigures
{
    /// <summary>A longer restatement chain is reported as not checkable instead of being followed.</summary>
    private const int MaxRestatements = 8;

    private static readonly JsonSerializerOptions PassportOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Reads the figure at its exact address as the caller, and keeps the amount found there.</summary>
    /// <exception cref="InvestigationException">The address is not one whose figure can be kept, or it could not be read.</exception>
    public static async Task<InvestigationFigureDto> CaptureAsync(HttpContext context, AmountPassportIdentityDto? source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (source is null || source.SubjectKind != AmountPassportFacts.LedgerKind || source.Scope is null
            || string.IsNullOrWhiteSpace(source.SubjectId) || source.SubjectId.Length > 512
            || new[] { source.AsOf, source.Revision, source.Scope.Basis, source.Scope.FundProfileId, source.Scope.EntityId,
                source.Scope.AccountId, source.Scope.OrganizationId }.Any(static value => value?.Length > 256))
        {
            throw new InvestigationException("invalid_figure",
                "Only a trial balance, posted ledger or retained report amount can be kept with an investigation.", 400);
        }

        var read = await ReadExactAsync(context, source, ct).ConfigureAwait(false);
        return read switch
        {
            { Outcome: InvestigationRecordReadOutcome.NotVisible } => throw new InvestigationException("figure_unavailable",
                "The figure was not found, or is not visible to you.", 404),
            { Outcome: InvestigationRecordReadOutcome.Found, Current: { ExactValue: { } value, Currency: { Length: > 0 } currency } } =>
                new InvestigationFigureDto(FigureId(source), read.Label ?? "Amount", source, value, currency, default),
            _ => throw new InvestigationException("figure_unavailable",
                "The figure's source could not state an amount and currency now, so it was not added.", 409)
        };
    }

    /// <summary>Reads what the figure's source states now, as the caller.</summary>
    public static async Task<InvestigationFigureRead> ReadCurrentAsync(HttpContext context, AmountPassportIdentityDto source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(source);
        try
        {
            if (TrialBalanceAmountProvenanceService.IsSubject(source.SubjectId))
            {
                return await ReadTrialBalanceAsync(context, source, ct).ConfigureAwait(false);
            }

            return ReportLedgerAmountProvenanceService.IsReportSubject(source.SubjectId)
                ? await ReadReportAsync(context, source, ct).ConfigureAwait(false)
                : await ReadExactAsync(context, source, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            LogUnavailable(context, ex);
            return new(InvestigationRecordReadOutcome.Unavailable);
        }
    }

    /// <summary>Compares the kept amount with the current one. Amounts in another currency, unit or scope are never compared.</summary>
    public static InvestigationFigureFreshnessDto Compare(InvestigationFigureDto figure, InvestigationFigureRead read)
    {
        ArgumentNullException.ThrowIfNull(figure);
        InvestigationFigureFreshnessDto Result(string status, string detail, string? value = null) => new(
            figure.FigureId, status, detail, figure.ExactValue, value, figure.Currency, value is null ? null : read.Current?.Identity);

        if (read.Outcome == InvestigationRecordReadOutcome.NotVisible)
        {
            return Result("NoLongerAvailable", "The figure is not found, or is no longer visible to you.");
        }

        if (read.Outcome == InvestigationRecordReadOutcome.Unavailable)
        {
            return Result("Unavailable", "The figure's source could not be read now. Nothing is known about whether it changed.");
        }

        if (read.NotComparable || read.Current is not { } current)
        {
            return Result("NotCheckable", read.Note ?? "The source states no amount that can be compared.");
        }

        if (string.IsNullOrEmpty(current.Currency) || !TryDecimal(current.ExactValue, out var now) || !TryDecimal(figure.ExactValue, out var then))
        {
            return Result("NotCheckable", "The source could not state a verified amount for this figure now. Open the figure to see why.");
        }

        if (!string.Equals(current.Currency, figure.Currency, StringComparison.Ordinal))
        {
            return Result("NotCheckable", "The source now states this figure in another currency, so the amounts are not compared.");
        }

        if (current.Unit != AmountPassportFacts.CurrencyUnit || current.Identity.Scope != figure.Source.Scope)
        {
            return Result("NotCheckable", "The source now states this figure for another scope or accounting basis, so the amounts are not compared.");
        }

        var note = read.Note is null ? string.Empty : $" {read.Note}";
        return then == now
            ? Result("Unchanged", $"The same amount as when it was added.{note}", current.ExactValue)
            : Result("Changed", $"Was {figure.ExactValue} {figure.Currency}, now {current.ExactValue} {figure.Currency}.{note}", current.ExactValue);
    }

    private static bool TryDecimal(string? text, out decimal value) => decimal.TryParse(text,
        NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);

    private static string FigureId(AmountPassportIdentityDto source) =>
        "fig-" + Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(source, NumberPassportJsonContext.Default.AmountPassportIdentityDto))[..24];

    private static async Task<InvestigationFigureRead> ReadTrialBalanceAsync(HttpContext context, AmountPassportIdentityDto source, CancellationToken ct)
    {
        if (EvidenceEndpoints.AuthorizeLedgerAmount(context, source, out var scope) is not null)
        {
            return new(InvestigationRecordReadOutcome.NotVisible);
        }

        var service = context.RequestServices.GetService<TrialBalanceAmountProvenanceService>();
        if (service is null)
        {
            return new(InvestigationRecordReadOutcome.Unavailable);
        }

        return await service.ReadCurrentBalanceAsync(source.SubjectId, scope, ct).ConfigureAwait(false) is { } current
            ? new(InvestigationRecordReadOutcome.Found, current.Reference, current.Label)
            : new(InvestigationRecordReadOutcome.NotVisible);
    }

    private static async Task<InvestigationFigureRead> ReadReportAsync(HttpContext context, AmountPassportIdentityDto source, CancellationToken ct)
    {
        var identity = source;
        for (var step = 0; step <= MaxRestatements; step++)
        {
            var (read, passport) = await ReadPassportAsync(context, identity, ct).ConfigureAwait(false);
            if (passport is null)
            {
                // The kept report is gone, or a release the caller may read could not be read now. A release
                // the caller may not read is not listed at all, so the note below never claims to cover it.
                return step == 0 ? read : Superseded("its amount could not be read");
            }

            var successors = passport.History.Where(static item => item.Kind == "successor").ToArray();
            if (successors.Length == 0)
            {
                return read with
                {
                    Note = step == 0
                        ? "Only report revisions you can read were checked, and none of them restates it."
                        : "Read from the latest released restatement you can read."
                };
            }

            if (successors.Length > 1 || EvidenceEndpoints.FindReportAmount(context, successors[0].Id, identity.SubjectId) is not { } next)
            {
                return Superseded("this figure could not be identified in it");
            }

            identity = next;
        }

        return Superseded("it was restated too many times to follow here");

        static InvestigationFigureRead Superseded(string reason) => new(InvestigationRecordReadOutcome.Found,
            Note: $"The report was restated, and {reason}. Open the report to compare.", NotComparable: true);
    }

    private static async Task<InvestigationFigureRead> ReadExactAsync(HttpContext context, AmountPassportIdentityDto source, CancellationToken ct) =>
        (await ReadPassportAsync(context, source, ct).ConfigureAwait(false)).Read;

    private static async Task<(InvestigationFigureRead Read, AmountPassportDto? Passport)> ReadPassportAsync(
        HttpContext context, AmountPassportIdentityDto source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        IResult result;
        try
        {
            result = await EvidenceEndpoints.ReadLedgerAmountPassportAsync(context, source, PassportOptions).ConfigureAwait(false);
        }
        catch (AmountPassportScopeMismatchException)
        {
            result = Results.StatusCode(StatusCodes.Status409Conflict);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            LogUnavailable(context, ex);
            return (new(InvestigationRecordReadOutcome.Unavailable), null);
        }

        if (result is IValueHttpResult { Value: AmountPassportDto passport })
        {
            var later = passport.History.Count(static item => item.Kind == "related-journal");
            return (new(InvestigationRecordReadOutcome.Found, passport.Reference with { ExactValue = passport.ExactValue }, passport.Label,
                later == 0 ? null : $"A posted line never changes, but {later} later {(later == 1 ? "journal refers" : "journals refer")} to it."), passport);
        }

        return ((result as IStatusCodeHttpResult)?.StatusCode switch
        {
            StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden or StatusCodes.Status404NotFound
                or StatusCodes.Status410Gone => new InvestigationFigureRead(InvestigationRecordReadOutcome.NotVisible),
            StatusCodes.Status400BadRequest or StatusCodes.Status409Conflict => new InvestigationFigureRead(
                InvestigationRecordReadOutcome.Found, Note: "The source no longer matches the address this figure was added from.", NotComparable: true),
            _ => new InvestigationFigureRead(InvestigationRecordReadOutcome.Unavailable)
        }, null);
    }

    private static void LogUnavailable(HttpContext context, Exception ex) =>
        context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("InvestigationFigures")
            .LogWarning("Investigation figure check unavailable ({ErrorType}).", ex.GetType().Name);
}
