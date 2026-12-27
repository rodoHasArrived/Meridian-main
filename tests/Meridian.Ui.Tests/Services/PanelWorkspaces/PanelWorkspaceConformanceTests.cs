using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Workstation.PanelWorkspaces;
using Meridian.Identity.Auth;
using Meridian.Ui.Services.Services.PanelWorkspaces;
using Xunit;

namespace Meridian.Ui.Tests.Services.PanelWorkspaces;

/// <summary>Runs the vectors the browser's codec and resolver also run (<c>conformance.test.ts</c>).</summary>
public sealed class PanelWorkspaceConformanceTests
{
    private static readonly JsonElement Vectors = LoadVectors();

    public static TheoryData<string> DecodeCases => Names("decode");
    public static TheoryData<string> ResolveCases => Names("resolve");
    public static TheoryData<string> TemplateIds => [.. PanelWorkspaceCatalog.Current.Templates.Select(static template => template.Id)];

    [Theory]
    [MemberData(nameof(DecodeCases))]
    public void Decoding_MatchesTheSharedVectors(string name)
    {
        var vector = Case("decode", name);
        var expected = vector.GetProperty("expected");

        var decoded = PanelWorkspaceCodec.Decode(vector.GetProperty("content").GetString()!);

        decoded.Status.ToString().ToLowerInvariant().Should().Be(expected.GetProperty("status").GetString());
        decoded.Issues.Select(static issue => $"{issue.Code} {issue.Path}".Trim()).Should().Equal(Strings(expected.GetProperty("issues")));
        if (decoded.Document is null)
        {
            expected.GetProperty("document").ValueKind.Should().Be(JsonValueKind.Null);
            return;
        }

        var encoded = PanelWorkspaceCodec.Encode(decoded.Document);
        JsonNode.DeepEquals(JsonNode.Parse(encoded), JsonNode.Parse(expected.GetProperty("document").GetRawText())).Should().BeTrue(encoded);
        PanelWorkspaceCodec.Encode(PanelWorkspaceCodec.Decode(encoded).Document!).Should().Be(encoded, "what was recovered must save and reopen unchanged");
    }

    [Theory]
    [MemberData(nameof(ResolveCases))]
    public void Resolving_MatchesTheSharedVectors(string name)
    {
        var vector = Case("resolve", name);
        var workspace = vector.GetProperty("workspace");
        var group = vector.GetProperty("group");
        var panel = vector.GetProperty("panel");
        var saved = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["workspaceId"] = "ws",
            ["name"] = "Vector",
            ["context"] = Node(workspace, "context"),
            ["unresolved"] = Node(workspace, "unresolved"),
            ["groups"] = new JsonArray(new JsonObject { ["id"] = "g", ["name"] = "Group", ["context"] = Node(group, "context"), ["unresolved"] = Node(group, "unresolved") }),
            ["panels"] = new JsonArray(new JsonObject
            {
                ["id"] = "p",
                ["type"] = panel.GetProperty("type").GetString(),
                ["groupId"] = panel.GetProperty("linked").GetBoolean() ? "g" : null,
                ["overrides"] = Node(panel, "overrides"),
                ["unresolved"] = Node(panel, "unresolved")
            })
        };
        var document = PanelWorkspaceCodec.Decode(saved.ToJsonString()).Document!;

        var resolved = PanelContextResolver.Resolve(
            document, document.Panels[0], DateOnly.Parse(vector.GetProperty("today").GetString()!, null), Strings(vector.GetProperty("staleIdentities")).ToHashSet());

        var expected = vector.GetProperty("expected");
        resolved.CanLoad.Should().Be(expected.GetProperty("canLoad").GetBoolean());
        resolved.Dimensions.Where(static entry => entry.State != PanelContextState.NotSet)
            .Select(static entry => string.Join(' ', new[] { entry.Dimension, Kebab(entry.State), Kebab(entry.Source), entry.Reason == PanelContextReason.None ? "" : Kebab(entry.Reason) }.Where(static part => part.Length > 0)))
            .Should().Equal(Strings(expected.GetProperty("dimensions")));
        var values = document with { Context = new(resolved.Values, []) };
        JsonNode.DeepEquals(JsonNode.Parse(PanelWorkspaceCodec.Encode(values))!["context"], JsonNode.Parse(expected.GetProperty("values").GetRawText())).Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(TemplateIds))]
    public void EveryTemplate_OpensCleanlyAndPlacesEveryPanelOnce(string id)
    {
        var document = PanelWorkspaceEditor.Create("ws", "Test", PanelWorkspaceCatalog.Current.FindTemplate(id));

        var decoded = PanelWorkspaceCodec.Decode(PanelWorkspaceCodec.Encode(document));

        decoded.Issues.Should().BeEmpty();
        PanelWorkspaceEditor.ListTabs(document.Layout).SelectMany(static tabs => tabs.PanelIds)
            .Should().BeEquivalentTo(document.Panels.Select(static panel => panel.Id));
    }

    [Fact]
    public void TheRegistry_OffersNoWayToExecuteApproveOrPost()
    {
        foreach (var panel in PanelWorkspaceCatalog.Current.Panels)
        {
            panel.Authority.Should().Be(PanelCapability.ReadOnlyAuthority);
            panel.Actions.Select(static action => action.Kind).Should().OnlyContain(static kind => kind == PanelActionDefinition.Refresh || kind == PanelActionDefinition.Navigate);
            panel.ReadPermissions.Should().NotBeEmpty().And.OnlyContain(static name => Enum.IsDefined(typeof(UserPermission), name));
        }
    }

    [Fact]
    public void Migrations_RunInOrderAndAreReported()
    {
        var saved = PanelWorkspaceCodec.Encode(PanelWorkspaceEditor.Create("ws", "Old"));
        PanelWorkspaceMigration Step(int from) => new(from, document =>
        {
            var node = JsonNode.Parse(document.GetRawText())!;
            node["name"] = $"{node["name"]}+{from}";
            return JsonSerializer.SerializeToElement(node);
        });

        var decoded = PanelWorkspaceCodec.Decode(saved, [Step(2), Step(1)], currentVersion: 3);

        decoded.Status.Should().Be(PanelWorkspaceDecodeStatus.Migrated);
        decoded.Document!.Name.Should().Be("Old+1+2");
        decoded.Document.SchemaVersion.Should().Be(3);
        PanelWorkspaceCodec.Decode(saved, [], currentVersion: 3).Issues.Single().Code.Should().Be("unsupported-version");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TextThatIsNotUnicode_IsRefusedNotThrown(bool escaped)
    {
        // Built here because test case data is stored as UTF-8, which would replace the character.
        var name = escaped ? "\\ud800" : new string((char)0xD800, 1);
        PanelWorkspaceCodec.Decode($$"""{"schemaVersion":1,"workspaceId":"ws","name":"{{name}}"}""").Status.Should().Be(PanelWorkspaceDecodeStatus.Rejected);
    }

    private static string Kebab(Enum value) => string.Concat(value.ToString().Select(static (character, index) => char.IsUpper(character) ? (index > 0 ? "-" : "") + char.ToLowerInvariant(character) : character.ToString()));

    private static JsonNode? Node(JsonElement owner, string name) => owner.TryGetProperty(name, out var value) ? JsonNode.Parse(value.GetRawText()) : null;

    private static IEnumerable<string> Strings(JsonElement array) => array.EnumerateArray().Select(static entry => entry.GetString()!);

    private static JsonElement Case(string set, string name) => Vectors.GetProperty(set).EnumerateArray().Single(entry => entry.GetProperty("name").GetString() == name);

    private static TheoryData<string> Names(string set) => [.. Vectors.GetProperty(set).EnumerateArray().Select(static entry => entry.GetProperty("name").GetString()!)];

    private static JsonElement LoadVectors()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Meridian.sln")))
            directory = directory.Parent;
        var path = Path.Combine(directory!.FullName, "tests", "fixtures", "panel-workspaces", "conformance.json");
        return JsonDocument.Parse(File.ReadAllText(path)).RootElement;
    }
}
