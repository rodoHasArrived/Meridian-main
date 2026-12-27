using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Application.EconomicScenarios;
using Meridian.Contracts.EconomicScenarios;

namespace Meridian;

/// <summary>Standalone calculation only. Dispatch before initializing the operational host.</summary>
internal static class EconomicScenarioCli
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        Converters = { new ExplicitInstantConverter() }
    };

    public static int Run(string[] args)
    {
        try
        {
            object result = args switch
            {
                [_, "study"] => Study(),
                [_, "sample"] => SyntheticStudy.Cases(),
                [_, "rank", var file] => InvestigationQueue.Rank(Read<EconomicCase[]>(file), 10),
                [_, "dispute", var file] => OperationalAlternatives.Dispute(Read<DisputeCase>(file)).ToArray(),
                [_, "capital", var file] => CapitalCompetition.Compare(Read<AllocationCase>(file)).ToArray(),
                [_, "amend", var file] => OperationalAlternatives.Amendments(Read<AmendmentCase>(file)).ToArray(),
                [_, "redeem", var file] => OperationalAlternatives.Redemption(Read<RedemptionCase>(file)).ToArray(),
                [_, "settlement", var file, var actual] => new
                {
                    InterestError = EconomicReplay.InterestError(Read<EconomicCase>(file), Read<SettlementEvidence>(actual))
                },
                _ => throw new ArgumentException("Use --economic-scenarios study | sample | rank|dispute|capital|amend|redeem <file.json> | settlement <case.json> <actual.json>")
            };
            Console.WriteLine(JsonSerializer.Serialize(result, Options));
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or JsonException or
            UnauthorizedAccessException or InvalidOperationException or ArithmeticException)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
    }

    private static T Read<T>(string path) where T : class
    {
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<T>(stream, Options) ?? throw new JsonException("Expected non-null input.");
    }

    private sealed class ExplicitInstantConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            var value = reader.GetString();
            // The year separator in a date-only string also occurs six characters from the end.
            // Require a time before testing the offset so parsing cannot infer the host time zone.
            if (value is not { Length: >= 17 } || value[10] != 'T' ||
                (!value.EndsWith('Z') && !(value.Length >= 22 && value[^6] is '+' or '-')))
                throw new JsonException("A timestamp requires an explicit offset or Z.");
            return reader.GetDateTimeOffset();
        }

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
            => writer.WriteStringValue(value);
    }

    private static object Study()
    {
        var queue = InvestigationQueue.Rank(SyntheticStudy.Cases(), 10);
        return new
        {
            Note = "Synthetic USD sensitivity only. Review time and real outcomes unmeasured.",
            Mandatory = queue.Mandatory.Length,
            Blocked = queue.Blocked.Length,
            Optional = queue.Optional.Length,
            Captured = SyntheticStudy.Evaluate(queue),
            queue.Decision,
            Example = queue.Optional[0]
        };
    }
}
