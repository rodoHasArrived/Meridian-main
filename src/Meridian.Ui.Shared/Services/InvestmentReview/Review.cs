using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meridian.Ui.Shared.Services.InvestmentReview;

public sealed record ReviewScope(string Tenant, string Company, string Entity, string Account,
    string InstrumentRevision, string Population, string Currency, string Family);

public sealed record ReviewSnapshot(ReviewScope Scope, DateOnly AsOf, DateTimeOffset Known,
    string Source, int Revision, int? Replaces, string Policy, JsonElement Facts);

public sealed record ReviewLine(string Label, string Value, string Unit, string Evidence);

public sealed class Review
{
    public List<ReviewLine> Lines { get; } = [];

    public void Add(string label, decimal? amount, string unit = "money", string source = "terms",
        string reason = "Missing evidence") =>
        Lines.Add(new(label, amount?.ToString("G29", CultureInfo.InvariantCulture) ?? reason, unit, source));

    public void State(string label, string value, string source) => Lines.Add(new(label, value, "status", source));

    public static void Require(bool valid)
    {
        if (!valid)
            throw new InvalidDataException("Unsupported or inconsistent evidence");
    }

    public static decimal Money(decimal value) => decimal.Round(value, 2, MidpointRounding.ToEven);

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    // Each replacement is a complete attested population for the same date.
    public static ReviewSnapshot Select(ReviewSnapshot[] history, ReviewScope scope, DateOnly date, DateTimeOffset cutoff)
    {
        Require(history.Length <= 4096 && history.All(x => x != null && x.Scope == scope));
        Require(scope.Currency is "USD" or "CAD" && !string.IsNullOrWhiteSpace(scope.Population) &&
            !string.IsNullOrWhiteSpace(scope.InstrumentRevision) && !string.IsNullOrWhiteSpace(scope.Account) &&
            !string.IsNullOrWhiteSpace(scope.Entity));
        ReviewSnapshot? prior = null;
        foreach (var group in history.Where(x => x.AsOf == date && x.Known <= cutoff)
                     .GroupBy(x => x.Revision).OrderBy(g => g.Key))
        {
            var item = group.First();
            Require(group.All(x => JsonSerializer.Serialize(x) == JsonSerializer.Serialize(item)));
            Require(item.Revision == (prior?.Revision ?? 0) + 1 && item.Replaces == prior?.Revision &&
                !string.IsNullOrWhiteSpace(item.Policy) && !string.IsNullOrWhiteSpace(item.Source) &&
                (prior == null || (item.Source == prior.Source && item.Known >= prior.Known)));
            prior = item;
        }
        return prior ?? throw new InvalidDataException("History unavailable");
    }

    internal static void ValidateFacts(ReviewSnapshot item)
    {
        Require(item.Facts.ValueKind == JsonValueKind.Object);
        foreach (var field in item.Facts.EnumerateObject())
        {
            if (field.Value.ValueKind == JsonValueKind.Array)
                Require(field.Value.GetArrayLength() <= 10000 &&
                    field.Value.EnumerateArray().All(x => x.ValueKind != JsonValueKind.Null));
        }
    }

    public static Review Calculate(ReviewSnapshot item, CancellationToken ct, DateTimeOffset? cutoff = null)
    {
        ct.ThrowIfCancellationRequested();
        ValidateFacts(item);
        var report = new Review();
        switch (item.Scope.Family)
        {
            case "E":
                item.Facts.Deserialize<Preferred>(Json)!.Project(report, item.AsOf);
                break;
            case "G":
                item.Facts.Deserialize<Mortgage>(Json)!.Project(report, item.AsOf, ct);
                break;
            case "H":
                item.Facts.Deserialize<Interest>(Json)!.Project(report, item.AsOf);
                break;
            case "K":
                item.Facts.Deserialize<Inventory>(Json)!.Project(report, item.AsOf, cutoff ?? item.Known, ct);
                break;
            case "F":
                item.Facts.Deserialize<Bullet>(Json)!.Project(report);
                break;
            default:
                throw new InvalidDataException();
        }
        ct.ThrowIfCancellationRequested();
        return report;
    }
}
