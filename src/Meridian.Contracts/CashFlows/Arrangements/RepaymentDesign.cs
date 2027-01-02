using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;

namespace Meridian.Contracts.CashFlows.Arrangements;

// The editor boundary uses invariant strings so neither JavaScript nor a desktop locale rounds terms.
public sealed record RepaymentDesignCash(string PaymentDate, string Available, string DownsideAvailable);

public sealed record RepaymentDesignDraft(
    string Name, string ForecastSource, string ForecastRevision, string ForecastAsOf, string Currency,
    string StartDate, string MaturityDate, string PaymentMonths, string Principal, string AnnualRatePercent,
    string FeePerPayment, string TargetCoverage, IReadOnlyList<RepaymentDesignCash> Forecast);

public sealed record RepaymentDesignRequest(RepaymentDesignDraft? Draft = null, string? Packet = null);

public sealed record RepaymentDesignPeriod(
    string PaymentDate, string OpeningBalance, string Interest, string Fee, string Principal, string ClosingBalance,
    string DebtService, string? Coverage, string? DownsideCoverage, string DownsideHeadroom, string DownsideShortfall);

public sealed record RepaymentDesignResponse(
    RepaymentDesignDraft? Draft, string? Packet, string? DefinitionJson, string? Fingerprint,
    IReadOnlyList<RepaymentDesignPeriod> Periods, string? TotalPayments, string? InterestDelta, IReadOnlyList<string> Errors)
{
    public bool IsHypothetical => true;
    public bool GrantsTransactionAuthority => false;
    public bool IsPostable => false;
}

internal sealed record RepaymentDesignEvidence(
    int Version, string Profile, string Builder, string Engine, string Kernel, RepaymentDesignDraft Draft,
    string DefinitionHash, IReadOnlyList<RepaymentDesignPeriod> Periods, string TotalPayments, string InterestDelta);

internal sealed record RepaymentDesignPacket(RepaymentDesignEvidence Evidence, string Fingerprint);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
    AllowDuplicateProperties = false)]
[JsonSerializable(typeof(RepaymentDesignRequest))]
[JsonSerializable(typeof(RepaymentDesignPacket))]
[JsonSerializable(typeof(RepaymentDesignEvidence))]
internal sealed partial class RepaymentDesignJson : JsonSerializerContext;

/// <summary>
/// Stateless workstation adapter. Reopen a user-held packet only if its original provenance and results
/// reproduce under the retained profile. A fingerprint detects changes and does not attest who authored it.
/// </summary>
public static class RepaymentDesign
{
    public const int MaxPacketBytes = 128 * 1024;
    private const int Version = 1;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static RepaymentDesignRequest ReadRequest(JsonElement body)
        => body.Deserialize(RepaymentDesignJson.Default.RepaymentDesignRequest)
            ?? throw new JsonException("A design request is required.");

    public static RepaymentDesignResponse Evaluate(RepaymentDesignRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        if ((request.Draft is null) == (request.Packet is null))
            return Fail("Provide one draft or one saved study.");
        if (request.Draft is { } draft)
            return Calculate(draft, ct);

        var text = request.Packet!;
        if (Encoding.UTF8.GetByteCount(text) > MaxPacketBytes)
            return Fail("Study exceeds 128 KiB.");
        try
        {
            var packet = JsonSerializer.Deserialize(text, RepaymentDesignJson.Default.RepaymentDesignPacket);
            if (packet?.Evidence is not { Version: Version } evidence || evidence.Profile != FinancialArrangementSculpting.Profile)
                return Fail("Unsupported study version or repayment profile.");
            if (Fingerprint(evidence) != packet.Fingerprint)
                return Fail("Study contents differ from the retained fingerprint.");
            var replay = Calculate(evidence.Draft, ct);
            return replay.Fingerprint == packet.Fingerprint
                ? replay : Fail("The retained methodology, definition or cash flows could not be reproduced.");
        }
        catch (JsonException)
        {
            return Fail("Open a complete, unmodified repayment design study.");
        }
    }

    private static RepaymentDesignResponse Calculate(RepaymentDesignDraft draft, CancellationToken ct)
    {
        if (!Label(draft.Name) || !Label(draft.ForecastSource) || !Label(draft.ForecastRevision))
            return Fail("Enter the project name, forecast source and revision (1–128 characters each).");
        if (!Date(draft.StartDate, out var start) || !Date(draft.MaturityDate, out var maturity))
            return Fail("Enter start and maturity dates as YYYY-MM-DD.");
        if (!Date(draft.ForecastAsOf, out var asOf) || asOf > start)
            return Fail("Forecast as-of must be a YYYY-MM-DD date on or before loan start.");
        if (draft.PaymentMonths is not ("1" or "3" or "6" or "12"))
            return Fail("Select monthly, quarterly, semiannual or annual payments.");
        if (!Number(draft.Principal, out var principal) || !Number(draft.AnnualRatePercent, out var rate)
            || !Number(draft.FeePerPayment, out var fee) || !Number(draft.TargetCoverage, out var target))
            return Fail("Enter principal, annual percent, fee and coverage as nonnegative decimals without grouping.");
        if (draft.Forecast is not { Count: >= 2 and <= 60 })
            return Fail("Supply 2–60 dated forecast rows.");
        var rows = draft.Forecast.ToArray();
        var forecast = new ArrangementServiceForecast[rows.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            if (row is null || !Date(row.PaymentDate, out var date) || !Number(row.Available, out var available)
                || !Number(row.DownsideAvailable, out var downside))
                return Fail($"Row {i + 1} needs a YYYY-MM-DD date and two nonnegative cash amounts.");
            forecast[i] = new(date, available, downside);
        }

        var result = FinancialArrangementSculpting.Calculate(new(FinancialArrangementSculpting.Profile,
            draft.Name, draft.ForecastSource, draft.Currency, start, maturity, int.Parse(draft.PaymentMonths, Invariant),
            principal, rate, fee, target, forecast), ct);
        if (result.Proposal is not { } proposal)
            return Fail(result.Diagnostics.Select(d => $"{d.Code} — {d.Message}").ToArray());

        var periods = result.Periods.Select(p => new RepaymentDesignPeriod(
            p.PaymentDate.ToString("yyyy-MM-dd", Invariant), Text(p.OpeningBalance), Text(p.Interest), Text(p.Fee),
            Text(p.Principal), Text(p.ClosingBalance), Text(p.DebtService),
            p.Base.Multiple is { } ratio ? Text(ratio) : null,
            p.Downside.Multiple is { } stress ? Text(stress) : null,
            Text(p.Downside.TargetHeadroom), Text(p.Downside.CashShortfall))).ToArray();
        var engine = proposal.EngineResult!.Evidence;
        var evidence = new RepaymentDesignEvidence(Version, FinancialArrangementSculpting.Profile,
            FinancialArrangementVersions.Builder, engine.EngineVersion, engine.KernelVersion,
            draft with { Forecast = rows }, proposal.DefinitionHash, periods, Text(proposal.Totals!.TotalPayments),
            Text(result.VersusEqualPrincipal!.Summary.Rows[1].InterestDelta!.Value));
        var fingerprint = Fingerprint(evidence);
        var packet = JsonSerializer.Serialize(new RepaymentDesignPacket(evidence, fingerprint),
            RepaymentDesignJson.Default.RepaymentDesignPacket);
        var definition = JsonSerializer.Serialize(proposal.Definition,
            FinancialArrangementJsonContext.Default.FinancialArrangementDefinition);
        return new(evidence.Draft, packet, definition, fingerprint, periods, evidence.TotalPayments, evidence.InterestDelta, []);
    }

    private static bool Label(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128 && !value.Any(char.IsControl);

    private static bool Date(string value, out DateOnly date)
        => DateOnly.TryParseExact(value, "yyyy-MM-dd", Invariant, DateTimeStyles.None, out date) && date != default;

    private static bool Number(string value, out decimal number)
    {
        number = 0;
        // Less than 29 digits precludes implicit decimal rounding. Reject grouped, signed and exponent forms.
        return value is { Length: > 0 and <= 28 } && char.IsAsciiDigit(value[0]) && char.IsAsciiDigit(value[^1])
            && value.All(c => char.IsAsciiDigit(c) || c == '.')
            && decimal.TryParse(value, NumberStyles.AllowDecimalPoint, Invariant, out number);
    }

    private static string Text(decimal value) => value.ToString("0.############################", Invariant);

    private static string Fingerprint(RepaymentDesignEvidence evidence)
        => Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(evidence, RepaymentDesignJson.Default.RepaymentDesignEvidence));

    private static RepaymentDesignResponse Fail(params string[] errors) => new(null, null, null, null, [], null, null, errors);
}
