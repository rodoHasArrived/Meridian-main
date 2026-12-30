#:project ../../../src/Meridian.Backtesting/Meridian.Backtesting.csproj
#:property PublishAot=false

using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Backtesting.EmbeddedOptions;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.SecurityMaster;

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    WriteIndented = true,
    RespectRequiredConstructorParameters = true,
    RespectNullableAnnotations = true,
    AllowDuplicateProperties = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    Converters = { new JsonStringEnumConverter<EmbeddedOptionObjective>(), new JsonStringEnumConverter<EmbeddedOptionHedgeMode>() }
};

try
{
    if (args is ["--example"])
    {
        Console.WriteLine(JsonSerializer.Serialize(Example(), json));
        return 0;
    }
    if (args is ["--compare"])
    {
        Compare(Example());
        return 0;
    }
    var input = args switch
    {
        [] => Example(),
        [var file] => JsonSerializer.Deserialize<StudyInput>(File.ReadAllText(file), json) ?? throw new JsonException("Missing study."),
        _ => throw new ArgumentException("Expected --example, --compare or a path to a study JSON file.")
    };
    var result = EmbeddedOptionStrategy.Evaluate(input.Study, input.Universe);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        result.Study.Objective,
        result.IsPostable,
        result.UninvestedEquity,
        result.Borrowed,
        result.NetRateSensitivityPerBp,
        Decisions = result.Decisions.Select(d => new
        {
            d.Offer.Run.SubjectKind,
            d.Offer.Run.SubjectId,
            d.Units,
            d.Reason,
            d.Score,
            d.Analytics,
            d.Paths,
            d.Disclosures
        }),
        result.Scenarios
    }, json));
    return 0;
}
catch (Exception error) when (error is ArgumentException or JsonException or IOException or ArithmeticException or InvalidOperationException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static void Compare(StudyInput input)
{
    string[] names = ["", "Callable", "Bullet", "Putable", "Loan", "Convertible"];
    string Name(EmbeddedOptionDecision d) => names[int.Parse(d.Offer.Run.SubjectId.ToString()[..8], System.Globalization.NumberStyles.HexNumber)];
    var instruments = EmbeddedOptionStrategy.Evaluate(input.Study, input.Universe);
    Console.WriteLine("Instrument    Maturity  Worst    OAS   Option  Dur(mat)  Dur(OA)  Flat      Down      Up");
    foreach (var d in instruments.Decisions)
        Console.WriteLine(d.Analytics is not { } a ? $"{Name(d),-12}  {d.Reason}"
            : $"{Name(d),-12}  {a.SpreadToMaturityBps,6:F0}  {a.SpreadToWorstBps,6:F0}  {a.OptionAdjustedSpreadBps,5:F0}  {a.OptionCostBps,6:F0}  {a.DurationToMaturity,8:F2}  {a.OptionAdjustedDuration,7:F2}  "
              + string.Join("  ", d.Paths.Values.Select(p => $"{p.PerUnit.Profit,7:F2}{(p.Exercise is null ? " " : "*")}")));
    Console.WriteLine("\nObjective             Hedge           Held                Flat      Down      Up");
    foreach (var objective in Enum.GetValues<EmbeddedOptionObjective>())
        Row(input.Study with { Objective = objective }, "None");
    foreach (var mode in Enum.GetValues<EmbeddedOptionHedgeMode>())
        Row(input.Study with { Objective = EmbeddedOptionObjective.SpreadToMaturity, Hedge = new(input.Hedge, mode) }, mode.ToString());

    void Row(EmbeddedOptionStudy study, string hedge)
    {
        var result = EmbeddedOptionStrategy.Evaluate(study, input.Universe);
        var held = string.Join(", ", result.Decisions.Where(d => d.Units > 0).Select(d => $"{d.Units} {Name(d)}"));
        Console.WriteLine($"{study.Objective,-20}  {hedge,-14}  {held,-18}  {string.Join("  ", result.Scenarios.Values.Select(s => $"{s.Return,8:P2}"))}");
    }
}

static StudyInput Example()
{
    var start = new DateOnly(2026, 1, 1);
    var cutoff = new DateTimeOffset(2026, 1, 1, 16, 0, 0, TimeSpan.Zero);
    var maturity = start.AddYears(7);
    // A 4% continuously compounded zero rate at yearly pillars.
    SecurityCurvePointDto[] points = [new(start.AddYears(1), .9607894392m), new(start.AddYears(2), .9231163464m),
        new(start.AddYears(3), .8868232448m), new(start.AddYears(4), .8520504043m), new(start.AddYears(5), .8186410213m),
        new(start.AddYears(6), .7865416373m), new(start.AddYears(7), .7557008932m)];
    var curve = new CashFlowCurveSnapshot(
        new(Id(100), "USD", SecurityCurveKind.Discount, "USD", null, null, "Actual365", SecurityCurveInterpolation.Linear, "synthetic", null, "example", cutoff),
        new(Id(101), Id(100), "USD", 1, start, cutoff, cutoff, "synthetic", "example", points, SecurityCurveRules.ContentSha256(start, points)));
    RatePath Shift(string name, decimal bps) => new(name, [new(start.AddMonths(3), bps)]);
    var study = new EmbeddedOptionStudy(start, cutoff, start.AddYears(2), curve, 10000, 1, 1, EmbeddedOptionObjective.OptionAdjustedSpread,
        new(100, .03m, "synthetic assumption"), [new("Flat", []), Shift("Down", -150), Shift("Up", 200)]);

    var coupon = new ContractualCashFlowStream("main", 1000, 6, DayCountConvention.Thirty360, .06m);
    ContractualExerciseEntry[] call = [new(CashFlowExerciseSide.Call, start.AddYears(1), null, CashFlowExerciseStyle.Bermudan, 100, "main",
        MinimumNoticeDays: 30, NoticeDayType: "Calendar")];
    ContractualExerciseEntry[] put = [new(CashFlowExerciseSide.Put, start.AddMonths(18), null, CashFlowExerciseStyle.European, 100, "main")];
    var loan = coupon with { FixedRate = .062m, PaymentMonths = 3, PrepaymentAllowed = true, PrepaymentPenaltyRate = .01m };
    return new(study, [
        Offer(1, coupon, 985, call), Offer(2, coupon, 1000), Offer(3, coupon, 1015, put),
        Offer(4, loan, 1000, subject: "Loan") with { RefinancingCostBps = 100 },
        Offer(5, coupon with { FixedRate = .02m }, 900) with { UnmodelledRights = ["Conversion into issuer shares"] }
    ])
    { Hedge = Offer(9, coupon with { FixedRate = .04m }, 1000) };

    static Guid Id(int n) => new(n, 0, 0, new byte[8]);
    EmbeddedOptionOffer Offer(int id, ContractualCashFlowStream stream, decimal cost, ContractualExerciseEntry[]? exercises = null, string subject = "Security")
    {
        var contract = new ContractualCashFlowContract(start, maturity, "USD", [stream], exercises);
        var request = new ContractualCashFlowRequest(start, cutoff);
        var source = subject == "Loan" ? $"loan:{Id(id)}:terms:1:servicing:1" : $"security:{Id(id)}:version:1";
        return new(new(Id(id + 200), subject, Id(id), cutoff, contract, request,
            ContractualCashFlowEngine.Calculate(contract, request, sourceVersion: source), "synthetic"), cost, cutoff, "synthetic", 100, []);
    }
}

internal sealed record StudyInput(EmbeddedOptionStudy Study, EmbeddedOptionOffer[] Universe)
{
    /// <summary>Used only by --compare. A study file sets study.hedge instead.</summary>
    [JsonIgnore]
    public EmbeddedOptionOffer Hedge { get; init; } = null!;
}
