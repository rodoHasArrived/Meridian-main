using System.Text.Json;
using System.Text.Json.Nodes;

namespace Meridian.Core.Config;

/// <summary>
/// Settings a new installation starts with that differ from the built-in defaults: the host
/// accepts simulated (paper) orders. Live execution stays off.
/// </summary>
/// <remarks>
/// A new installation is one without a configuration file. Meridian applies these when it creates
/// that file, and to a host that starts before it exists. An existing file is never changed, and
/// one that does not mention paper orders keeps refusing them.
/// </remarks>
public static class NewInstallationDefaults
{
    /// <summary>Host configuration key that lets the order gate accept simulated orders.</summary>
    public const string PaperOrdersKey = "Execution:Brokerage:BrokerFlows:paper:PaperOrderFlowEnabled";

    private const string Section = "Execution";

    /// <summary>
    /// The same settings as flat keys, for a host started without a configuration file. Add them
    /// below every other source, so files, environment variables and arguments still override them.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> HostSettings { get; } =
        new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [PaperOrdersKey] = "true" };

    /// <summary>Adds the settings to a configuration about to be saved for the first time.</summary>
    public static AppConfig Apply(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.AdditionalSections?.Keys.Any(IsSection) == true)
            return config;

        using var section = JsonDocument.Parse(CreateSection().ToJsonString());
        return WithSection(config, Section, section.RootElement);
    }

    /// <summary>Adds the settings to the sections a new document carries beyond its own model.</summary>
    public static void AddTo(IDictionary<string, JsonElement> sections)
    {
        ArgumentNullException.ThrowIfNull(sections);
        if (sections.Keys.Any(IsSection))
            return;
        using var section = JsonDocument.Parse(CreateSection().ToJsonString());
        sections[Section] = section.RootElement.Clone();
    }

    private static AppConfig WithSection(AppConfig config, string name, JsonElement value)
    {
        var sections = config.AdditionalSections is null
            ? new Dictionary<string, JsonElement>()
            : new Dictionary<string, JsonElement>(config.AdditionalSections);
        sections[name] = value.Clone();
        return config with { AdditionalSections = sections };
    }

    /// <summary>
    /// The document to write to <paramref name="path"/> for a caller that replaces the whole file.
    /// A new file gets these settings. When a file is already there and the replacement says nothing
    /// about execution, the file's own execution section is kept, whatever it says.
    /// </summary>
    public static AppConfig ForWrite(AppConfig config, string path)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!File.Exists(path))
            return Apply(config);
        if (config.AdditionalSections?.Keys.Any(IsSection) == true)
            return config;

        try
        {
            using var existing = JsonDocument.Parse(File.ReadAllText(path),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (existing.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in existing.RootElement.EnumerateObject())
                {
                    if (IsSection(property.Name))
                        return WithSection(config, property.Name, property.Value);
                }
            }
        }
        catch (JsonException)
        {
            // Setup may replace a damaged file. What it said about orders is unknown, so paper orders stay off.
        }

        return config;
    }

    /// <summary>
    /// Keeps the execution section of <paramref name="current"/> in a replacement that does not
    /// mention it, so a save that omits the section is not read as a request to remove it.
    /// </summary>
    public static AppConfig KeepExecution(AppConfig next, AppConfig current)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(current);
        if (next.AdditionalSections?.Keys.Any(IsSection) == true)
            return next;
        var retained = current.AdditionalSections?.FirstOrDefault(section => IsSection(section.Key));
        return retained is { Key: not null } section ? WithSection(next, section.Key, section.Value) : next;
    }

    /// <summary>Adds the settings to a new configuration document. A document with its own execution section is left as it is.</summary>
    public static void AddTo(JsonObject document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!document.Any(property => IsSection(property.Key)))
            document[Section] = CreateSection();
    }

    private static JsonObject CreateSection() => new()
    {
        ["Brokerage"] = new JsonObject
        {
            ["BrokerFlows"] = new JsonObject
            {
                ["paper"] = new JsonObject { ["PaperOrderFlowEnabled"] = true }
            }
        }
    };

    private static bool IsSection(string name) => name.Equals(Section, StringComparison.OrdinalIgnoreCase);
}
