using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Commands;
using Meridian.Application.Composition;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Serialization;
using Meridian.Tests.Identity;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Platform.Results;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Core;
using static Meridian.Tests.SecurityMaster.Workbench.SecurityMasterCreationGateTests;
using Harness = Meridian.Tests.SecurityMaster.Workbench.SecurityCreationGovernanceTests.Harness;

namespace Meridian.Tests.SecurityMaster.Workbench;

/// <summary>
/// Under the Institutional profile no automated ingest creates a security: Polygon, Nasdaq Trader and the
/// CSV and JSON file import each stage a creation draft that a different person approves, over the real
/// workbench and the real create. Under the Standard profile they create directly, as before.
/// </summary>
[Trait("Category", "Unit")]
[Collection("Sequential")]
public sealed class GovernedIngestCreationTests : IDisposable
{
    private const string Author = "synthetic.importer";
    private const string Reviewer = "ops.reviewer";

    public static TheoryData<string> Sources => new("polygon", "nasdaq-trader", "csv", "json");
    public static TheoryData<string> Feeds => new("polygon", "nasdaq-trader");

    private readonly string _root = Directory.CreateTempSubdirectory("meridian-governed-ingest-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [MemberData(nameof(Sources))]
    public async Task Institutional_StagesOneDraft_FindsItAgain_AndNeedsASecondPerson(string source)
    {
        var harness = new Harness();
        var gate = Gate(harness);

        var (first, output, _) = await RunAsync(source, harness, gate, new Authority(Author));

        first.Success.Should().BeTrue("a staged draft is not a failure");
        output.Should().Contain("Imported  : 0").And.Contain("Creation drafts staged : 1").And.Contain("Creations refused      : 0");
        harness.Canonical.Appended.Should().BeEmpty("nothing exists until the draft is approved and published");
        var draft = (await OpenDraftsAsync(harness)).Should().ContainSingle().Subject;
        SecurityMasterSecurityCreation.Parse(draft.RevisionId, draft.FieldValue).ProposedBy.Should().Be(Author);

        // Every run gives its rows new security ids, so the open draft is found by its identifiers.
        var (rerun, rerunOutput, _) = await RunAsync(source, harness, gate, new Authority(Author));

        rerun.Success.Should().BeTrue();
        rerunOutput.Should().Contain("Creation drafts staged : 0").And.Contain("Drafts awaiting review : 1").And.Contain("Skipped   : 1")
            .And.Contain(draft.RevisionId.ToString("D"));
        (await OpenDraftsAsync(harness)).Should().ContainSingle();

        await harness.Invoking(h => h.SubmitAsync(draft.RevisionId, Author, reviewer: Author, draft.SecurityId))
            .Should().ThrowAsync<ArgumentException>("the author cannot review their own proposal");
        await harness.SubmitAsync(draft.RevisionId, Author, Reviewer, draft.SecurityId);
        await harness.Invoking(h => h.ApproveAsync(draft.RevisionId, Author, draft.SecurityId))
            .Should().ThrowAsync<ArgumentException>("the author cannot approve their own proposal");
        harness.Canonical.Upserted.Should().BeEmpty();

        await harness.ApproveAsync(draft.RevisionId, Reviewer, draft.SecurityId);
        await harness.PublishAsync(draft.RevisionId, draft.SecurityId);

        harness.Canonical.Upserted.Should().ContainSingle().Which.SecurityId.Should().Be(draft.SecurityId);
        var (after, afterOutput, _) = await RunAsync(source, harness, gate, new Authority(Author));
        after.Success.Should().BeTrue();
        afterOutput.Should().Contain("Skipped   : 1");
        harness.Canonical.Upserted.Should().ContainSingle("a mastered security is neither created nor staged again");
        (await OpenDraftsAsync(harness)).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public async Task Institutional_OnAHostWithoutTheWorkbench_RefusesWithTheReasonAndFails(string source)
    {
        var harness = new Harness();
        var gate = new SecurityMasterCreationGate(harness.Governance, new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), harness.Revisions);

        var (result, output, _) = await RunAsync(source, harness, gate, new Authority(Author));

        result.Error.Should().Be(ErrorCode.ValidationFailed);
        output.Should().Contain("Creations refused      : 1").And.Contain("Failed    : 1")
            .And.Contain("GovernedCreationRequired: 1 new securities were not created.").And.Contain("stageDrafts=true");
        harness.Canonical.Appended.Should().BeEmpty();
        (await OpenDraftsAsync(harness)).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public async Task Institutional_WithoutAValidatedPerson_IsRefusedBeforeAnyWrite(string source)
    {
        foreach (var authority in new ISecurityMasterCliImportAuthority?[] { null, new Authority(null), new Authority(" ") })
        {
            var harness = new Harness();

            var (result, _, error) = await RunAsync(source, harness, Gate(harness), authority);

            result.Error.Should().Be(ErrorCode.AuthenticationFailed);
            error.Should().Contain("requires a validated operator or workload authority");
            harness.Canonical.Appended.Should().BeEmpty();
            (await OpenDraftsAsync(harness)).Should().BeEmpty();
        }
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public async Task Standard_CreatesDirectly_AndStagesNothing(string source)
    {
        var harness = new Harness(profile: SecurityMasterGovernanceProfile.Standard);

        var (result, output, _) = await RunAsync(source, harness, Gate(harness), new Authority(Author));

        result.Success.Should().BeTrue();
        output.Should().Contain("Imported  : 1").And.NotContain("Creation drafts");
        harness.Canonical.Upserted.Should().ContainSingle();
        (await OpenDraftsAsync(harness)).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Feeds))]
    public async Task Standard_ProviderFeed_StillNeedsNobody_AndKeepsItsAttribution(string source)
    {
        var harness = new Harness(profile: SecurityMasterGovernanceProfile.Standard);

        var (result, _, _) = await RunAsync(source, harness, Gate(harness), authority: null);

        result.Success.Should().BeTrue("the Standard profile adds no new refusal");
        harness.Canonical.Appended.Should().ContainSingle().Which.Actor.Should().Be("feed-provider");
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public async Task Institutional_ACallerThatComposesNoGate_IsStillRefusedByTheService(string source)
    {
        var harness = new Harness();

        var (result, output, _) = await RunAsync(source, harness, gate: null, new Authority(Author));

        result.Error.Should().Be(ErrorCode.ValidationFailed);
        output.Should().Contain("GovernedCreationRequired").And.Contain("Creations refused      : 1");
        harness.Canonical.Appended.Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{ "SecurityMasterWorkbench": { "GovernanceProfile": "Institutional" } }""", null, true)]
    [InlineData("""{ "SecurityMasterWorkbench": { "GovernanceProfile": "Standard" } }""", "Institutional", true)]
    [InlineData("""{ "SecurityMasterWorkbench": { "RequireGovernedTermAmendments": true } }""", null, false)]
    [InlineData("{}", null, false)]
    [InlineData(null, null, false)]
    public void CommandLineHost_ReadsTheProfileTheWebHostReads(string? file, string? environmentValue, bool requiresApproval)
    {
        using var environment = new EnvironmentVariableScope().Set("SecurityMasterWorkbench__GovernanceProfile", environmentValue);
        var path = Path.Combine(_root, "appsettings.json");
        if (file is not null)
            File.WriteAllText(path, file);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSecurityMasterGovernanceRequirements();
        services.DeclareSecurityMasterGovernanceProfile(path);
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<ISecurityMasterCreationGate>().BeginRun().RequiresApproval.Should().Be(requiresApproval);
        provider.GetRequiredService<ISecurityMasterGovernanceRequirements>().Current.RequireGovernedTermAmendments
            .Should().Be(requiresApproval, "only the profile is read");
    }

    [Fact]
    public async Task CommandLineHost_WithAnUnreadableProfile_RefusesToStart()
    {
        var path = Path.Combine(_root, "appsettings.json");
        File.WriteAllText(path, """{ "SecurityMasterWorkbench": { "GovernanceProfile": "Institutionnal" } }""");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSecurityMasterGovernanceRequirements();
        services.DeclareSecurityMasterGovernanceProfile(path);
        await using var provider = services.BuildServiceProvider();

        await provider.GetRequiredService<SecurityMasterGovernanceProfileGuard>()
            .Invoking(guard => guard.StartAsync(default)).Should().ThrowAsync<InvalidOperationException>();
    }

    private async Task<(CliResult Result, string Output, string Error)> RunAsync(
        string source, Harness harness, ISecurityMasterCreationGate? gate, ISecurityMasterCliImportAuthority? authority)
    {
        var (originalOut, originalError) = (Console.Out, Console.Error);
        // Progress callbacks can still write after the import returns, so the writers are never disposed.
        var output = new StringWriter();
        var error = new StringWriter();
        var synchronized = TextWriter.Synchronized(output);
        Console.SetOut(synchronized);
        Console.SetError(error);
        try
        {
            var command = new SecurityMasterCommands(Importer(harness, gate), Logger.None, harness.Canonical.Service,
                fileImportAuthority: authority, dataRoot: _root, securityMasterStore: harness.Store, creationGate: gate);
            var request = Request("INGST");
            var result = source switch
            {
                "polygon" => await command.AdmitPolygonAsync(
                    [new PolygonReferenceMapping(new("INGST", "CS", true, "USD", null, null), PolygonMappingStatus.Supported, null, request,
                        JsonSerializer.SerializeToElement(new { ticker = "INGST" }), new("USD", "observed", "synthetic"), true)],
                    dryRun: false, CancellationToken.None),
                "nasdaq-trader" => await command.AdmitNasdaqTraderAsync(harness.Canonical.Service, [request], CancellationToken.None),
                _ => await command.ExecuteAsync(["--security-master-ingest", WriteFile(source, request)])
            };
            lock (synchronized)
                return (result, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }

    private string WriteFile(string extension, CreateSecurityRequest request)
    {
        var path = Path.Combine(_root, $"securities.{extension}");
        File.WriteAllText(path, extension == "csv"
            ? "Ticker,Name,AssetClass,Currency\nINGST,Synthetic listing,Equity,USD\n"
            : JsonSerializer.Serialize([request with { SecurityId = Guid.Empty }], SecurityMasterJsonContext.Default.ListCreateSecurityRequest));
        return path;
    }

    private sealed class Authority(string? person) : ISecurityMasterCliImportAuthority
    {
        public bool TryResolveActor(out string actor)
        {
            actor = person ?? string.Empty;
            return person is not null;
        }
    }
}
