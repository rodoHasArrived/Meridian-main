#:project ../../../src/Meridian.Contracts/Meridian.Contracts.csproj
#:property PublishAot=false

using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.SecurityMaster;

var options = new JsonSerializerOptions
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    WriteIndented = true,
    RespectRequiredConstructorParameters = true,
    RespectNullableAnnotations = true,
    AllowDuplicateProperties = false,
    Converters = { new ForecastDecimalConverter() },
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
};

try
{
    if (args is not ([_] or [_, "--definition"]))
        throw new ArgumentException("Usage: Sculpt.cs <forecast.json> [--definition]");
    using var file = File.OpenRead(args[0]);
    if (file.Length > 65536)
        throw new ArgumentException("Forecast exceeds 64 KiB.");
    var request = JsonSerializer.Deserialize<ArrangementSculptingRequest>(file, options)
        ?? throw new JsonException("Supply a forecast.");
    var result = FinancialArrangementSculpting.Calculate(request);
    if (result.Proposal is not { } preview)
    {
        Console.Error.WriteLine(JsonSerializer.Serialize(result.Diagnostics, options));
        return 2;
    }
    Console.WriteLine(args.Length == 2
        ? JsonSerializer.Serialize(preview.Definition, options)
        : JsonSerializer.Serialize(result, options));
    return 0;
}
catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

internal sealed class ForecastDecimalConverter : JsonConverter<decimal>
{
    public override decimal Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var token = document.RootElement;
        return token.ValueKind == JsonValueKind.Number && SecurityScheduleDecimal.TryRead(token, out var value)
            ? value : throw new JsonException("Use an exactly representable JSON decimal number.");
    }

    public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options)
        => writer.WriteNumberValue(value);
}
