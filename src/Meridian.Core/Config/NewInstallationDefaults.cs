using System.Text.Json;
using System.Text.Json.Nodes;

namespace Meridian.Core.Config;

/// <summary>
/// Settings a new installation starts with that differ from the built-in defaults: the host
/// accepts simulated (paper) orders. Live execution stays off.
/// </summary>
/// <remarks>
/// Meridian applies these when it creates the configuration file of a new installation, and to a
/// host that starts before the file exists. See <see cref="IsNewInstallation"/>. An existing file
/// is never switched on, and one that does not mention paper orders keeps refusing them.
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

    /// <summary>
    /// True when nothing at <paramref name="path"/> shows an earlier choice: no file, no retained,
    /// backed-up or damaged copy of one beside it, and no environment-specific or working-directory
    /// settings file that already states whether paper orders are accepted.
    /// </summary>
    public static bool IsNewInstallation(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        path = Path.GetFullPath(path);
        return !File.Exists(path) && !HasEarlierCopy(path) && !OtherSettingsFiles(path).Any(MayStatePaperOrders);
    }

    /// <summary>Adds the settings unless the configuration already has an execution section.</summary>
    public static AppConfig Apply(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (HasSection(config))
            return config;
        using var section = JsonDocument.Parse(CreateSection().ToJsonString());
        return WithSection(config, Section, section.RootElement);
    }

    /// <summary>
    /// The document to write to <paramref name="path"/> for a caller that replaces the whole file.
    /// A new installation gets these settings. When a file is already there and the replacement says
    /// nothing about execution, the file's own execution section is kept, whatever it says.
    /// </summary>
    public static AppConfig ForWrite(AppConfig config, string path)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (HasSection(config))
            return config;
        if (IsNewInstallation(path))
            return Apply(config);
        if (ReadSection(path) is not { } retained)
            return config;
        using var section = JsonDocument.Parse(retained.Value?.ToJsonString() ?? "null");
        return WithSection(config, retained.Key, section.RootElement);
    }

    /// <summary>
    /// Prepares a template for <paramref name="path"/>. Over an existing file the file's execution
    /// section replaces the template's, and is left out when the file has none.
    /// </summary>
    public static void PrepareTemplate(JsonObject template, string path)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (!File.Exists(path))
            return;
        foreach (var name in template.Select(property => property.Key).Where(IsSection).ToArray())
            template.Remove(name);
        if (ReadSection(path) is { } retained)
            template[retained.Key] = retained.Value;
    }

    /// <summary>
    /// Keeps the execution section of <paramref name="current"/> in a replacement that does not
    /// mention it, so a save that omits the section is not read as a request to remove it.
    /// </summary>
    public static AppConfig KeepExecution(AppConfig next, AppConfig current)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(current);
        if (HasSection(next))
            return next;
        var retained = current.AdditionalSections?.FirstOrDefault(section => IsSection(section.Key));
        return retained is { Key: not null } section ? WithSection(next, section.Key, section.Value) : next;
    }

    /// <summary>Adds the settings to a new document. One with its own execution section is left as it is.</summary>
    public static void AddTo(JsonObject document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!document.Any(property => IsSection(property.Key)))
            document[Section] = CreateSection();
    }

    private static bool HasEarlierCopy(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!Directory.Exists(directory))
            return false;
        var name = Path.GetFileName(path);
        string[] copies = [name + ".last-known-good", name + ".invalid-", name + ".backup"];
        return Directory.EnumerateFiles(directory, name + ".*").Select(Path.GetFileName)
            .Any(file => copies.Any(copy => file!.StartsWith(copy, StringComparison.OrdinalIgnoreCase)));
    }

    private static IEnumerable<string> OtherSettingsFiles(string path)
    {
        // The host also reads settings files from its working directory, below this one.
        var working = Directory.GetCurrentDirectory();
        string?[] environments =
        [
            Environment.GetEnvironmentVariable("MDC_ENVIRONMENT"),
            Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT"),
            Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"),
            "Production"
        ];
        var names = environments.Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var beside = names.Select(name => Path.ChangeExtension(path, null) + "." + name + Path.GetExtension(path));
        return beside
            .Concat(names.Select(name => Path.Combine(working, $"appsettings.{name}.json")))
            .Append(Path.Combine(working, "appsettings.json"))
            .Where(File.Exists);
    }

    private static bool MayStatePaperOrders(string path)
    {
        try
        {
            return States(JsonNode.Parse(File.ReadAllText(path), documentOptions: ReadOptions), string.Empty);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return true;
        }

        static bool States(JsonNode? node, string key) => node is JsonObject section
            ? section.Any(property => States(property.Value, key.Length == 0 ? property.Key : $"{key}:{property.Key}"))
            : key.Equals(PaperOrdersKey, StringComparison.OrdinalIgnoreCase);
    }

    private static KeyValuePair<string, JsonNode?>? ReadSection(string path)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path), documentOptions: ReadOptions) is JsonObject document)
            {
                foreach (var property in document)
                {
                    if (IsSection(property.Key))
                        return new(property.Key, property.Value?.DeepClone());
                }
            }
        }
        catch (JsonException)
        {
            // Setup may replace a damaged file. What it said about orders is unknown, so paper orders stay off.
        }

        return null;
    }

    private static JsonDocumentOptions ReadOptions => new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    private static AppConfig WithSection(AppConfig config, string name, JsonElement value)
    {
        var sections = config.AdditionalSections is null
            ? new Dictionary<string, JsonElement>()
            : new Dictionary<string, JsonElement>(config.AdditionalSections);
        sections[name] = value.Clone();
        return config with { AdditionalSections = sections };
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

    private static bool HasSection(AppConfig config) => config.AdditionalSections?.Keys.Any(IsSection) == true;

    private static bool IsSection(string name) =>
        name.Equals(Section, StringComparison.OrdinalIgnoreCase) || name.StartsWith(Section + ":", StringComparison.OrdinalIgnoreCase);
}
