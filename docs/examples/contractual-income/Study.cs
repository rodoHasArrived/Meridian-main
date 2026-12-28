#:project ../../../src/Meridian.Backtesting/Meridian.Backtesting.csproj
#:property PublishAot=false

using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Backtesting.ContractualIncome;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.SecurityMaster;

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    WriteIndented = true,
    RespectRequiredConstructorParameters = true,
    RespectNullableAnnotations = true,
    AllowDuplicateProperties = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    Converters = { new JsonStringEnumConverter<IncomeObjective>(), new JsonStringEnumConverter<IncomeAllocationMethod>() }
};

try
{
    if (args is ["--example"])
    {
        Console.WriteLine(JsonSerializer.Serialize(Example(), json));
        return 0;
    }
    var input = args switch
    {
        [] => Example(),
        ["--complementary"] => Example(complementary: true),
        [var file] => JsonSerializer.Deserialize<StudyInput>(File.ReadAllText(file), json)
            ?? throw new JsonException("Missing study."),
        _ => throw new ArgumentException("Expected --example, --complementary or a path to a study JSON file.")
    };
    var result = IncomeStrategy.Evaluate(input.Study, input.Universe);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        result.Study.Objective,
        result.Study.AllocationMethod,
        result.Optimization,
        result.IsPostable,
        result.Uninvested,
        result.Coverage,
        Decisions = result.Decisions.Select(d => new
        {
            d.Candidate.BaseRun.SubjectKind,
            d.Candidate.BaseRun.SubjectId,
            d.Candidate.BaseRun.RunId,
            StressRunId = d.Candidate.StressRun?.RunId,
            d.Score,
            d.Units,
            d.Invested,
            d.Reason,
            d.BasePerUnit,
            d.StressPerUnit,
            d.AdditionalPerUnit,
            d.LifetimeComparison
        }),
        result.Base,
        result.Stress,
        result.AdditionalScenarios
    }, json));
    return 0;
}
catch (Exception error) when (error is ArgumentException or JsonException or IOException or ArithmeticException or InvalidOperationException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static StudyInput Example(bool complementary = false)
{
    var start = new DateOnly(2026, 1, 1);
    var cutoff = new DateTimeOffset(2026, 1, 1, 16, 0, 0, TimeSpan.Zero);
    var call = start.AddMonths(6);
    var end = start.AddYears(1);
    var curveId = Id(1);
    SecurityCurvePointDto[] points = [new(end, .96m)];
    var discount = new CashFlowCurveSnapshot(
        new(curveId, "USD", SecurityCurveKind.Discount, "USD", null, null, "Actual365",
            SecurityCurveInterpolation.Linear, "synthetic", null, "example", cutoff),
        new(Id(2), curveId, "USD", 1, start, cutoff, cutoff, "synthetic", "example", points,
            SecurityCurveRules.ContentSha256(start, points)));
    var study = new IncomeStudy(start, cutoff, end, discount, 1100, 1, 1, IncomeObjective.CarryAndRoll, FundingRate: .01m);
    var coupon = new ContractualCashFlowStream("main", 1000, 6, DayCountConvention.Thirty360, .08m);
    var bond = new ContractualCashFlowContract(start, end, "USD", [coupon],
        [new(CashFlowExerciseSide.Call, call, null, CashFlowExerciseStyle.European, 100, "main")]);
    var loan = new ContractualCashFlowContract(start, end, "USD", [coupon with { FixedRate = .02m }]);
    var request = new ContractualCashFlowRequest(start, cutoff);
    var stress = request with { Exercises = [new(CashFlowExerciseSide.Call, call, "main", call, call, 1000)] };
    if (complementary)
    {
        var pair = study with
        {
            Budget = 200,
            MaxPositions = 2,
            FundingRate = 0,
            Objective = IncomeObjective.LowerScenarioReturn,
            AllocationMethod = IncomeAllocationMethod.ScenarioOptimizedV1,
            Withdrawals = new Dictionary<DateOnly, decimal> { [call] = 110 }
        };
        var stream = new ContractualCashFlowStream("main", 100, 6, DayCountConvention.Thirty360, .10m);
        var terms = bond with { Streams = [stream] };
        var called = request with { Exercises = [new(CashFlowExerciseSide.Call, call, "main", call, call, 100)] };
        return new(pair, [
            new(Packet(5, terms, called), 100, cutoff, "synthetic", 1, StressRun: Packet(6, terms, request)),
            new(Packet(7, terms, request, 9), 100, cutoff, "synthetic", 1, StressRun: Packet(8, terms, called, 9))
        ]);
    }
    return new(study, [
        new(Packet(5, bond, request), 1050, cutoff, "synthetic", 1, StressRun: Packet(6, bond, stress)),
        new(Packet(7, loan, request), 1000, cutoff, "synthetic", 1)
    ]);

    static Guid Id(int n) => new(n, 0, 0, new byte[8]);
    ContractualCashFlowRun Packet(int number, ContractualCashFlowContract contract, ContractualCashFlowRequest scenario, int security = 3)
    {
        var isLoan = contract == loan;
        var subject = isLoan ? Id(4) : Id(security);
        var source = isLoan ? $"loan:{subject}:terms:1:servicing:1" : $"security:{subject}:version:1";
        return new(Id(number), isLoan ? "Loan" : "Security", subject, cutoff, contract, scenario,
            ContractualCashFlowEngine.Calculate(contract, scenario, sourceVersion: source), "synthetic");
    }
}

internal sealed record StudyInput(IncomeStudy Study, IncomeCandidate[] Universe);
