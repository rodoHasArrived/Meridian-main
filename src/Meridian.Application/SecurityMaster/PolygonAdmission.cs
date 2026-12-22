using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Infrastructure.Adapters.Polygon;

namespace Meridian.Application.SecurityMaster;

internal sealed record PolygonAdmissionRates(int Total, int Completed)
{
    public int Exceptions => Total - Completed;
    public double CompletionRate => Total == 0 ? 0 : (double)Completed / Total;
    public double ExceptionRate => Total == 0 ? 0 : (double)Exceptions / Total;

    public override string ToString() =>
        $"{Completed}/{Total} completion ({CompletionRate:P2}), {Exceptions}/{Total} exceptions ({ExceptionRate:P2})";
}

internal sealed record PolygonAdmission(IReadOnlyList<PolygonReferenceMapping> Rows)
{
    public PolygonAdmissionRates Previous => new(Rows.Count, Rows.Count(r => r.PreviouslySupported));
    public PolygonAdmissionRates Proposed => new(Rows.Count, Rows.Count(IsAdmitted));

    internal static bool IsAdmitted(PolygonReferenceMapping row) =>
        row.Status == PolygonMappingStatus.Supported
        && row.Currency is { Code: not null, Status: "observed" or "derived" }
        && row.Request is { CommonTerms.ValueKind: JsonValueKind.Object } request
        && request.CommonTerms.TryGetProperty("currency", out var currency)
        && currency.ValueKind == JsonValueKind.String
        && currency.GetString() == row.Currency.Code;

    private static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new JsonStringEnumConverter<PolygonMappingStatus>() }
    };

    // Keep provider fields outside canonical terms, which are rebuilt from the typed domain snapshot.
    public async Task<string> SaveAsync(string dataRoot, CancellationToken ct)
    {
        var directory = Directory.CreateDirectory(Path.Combine(dataRoot, "security-master", "polygon"));
        var path = Path.Combine(directory.FullName, $"{Guid.NewGuid():N}.json");
        await using (var stream = new FileStream(path + ".partial", FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            await JsonSerializer.SerializeAsync(stream, this, Options, cancellationToken: ct).ConfigureAwait(false);
        File.Move(path + ".partial", path);
        return path;
    }
}
