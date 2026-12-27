using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Services;
using FsCheck.Xunit;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class WorkstationEndpointContractCompatibilityTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    [Fact]
    public void WorkstationContracts_Fingerprint_ShouldMatchApprovedSnapshot()
    {
        var descriptor = BuildDescriptor(
        [
            typeof(TradingOperatorReadinessDto),
            typeof(OperatorInboxDto),
            typeof(TradingAcceptanceGateDto),
            typeof(OperatorWorkItemDto),
            typeof(TradingReplayReadinessDto),
            typeof(TradingReportPackReadinessDto),
            typeof(TradingLiveOperationRequirementDto),
            typeof(PaperSessionReplayVerificationDto)
        ]);

        var hash = ComputeSha256(descriptor);
        hash.Should().Be("0C7859411009F42CBFF461D902D434F43C81536AA96D7FB8CDDEEE19CB01E2FB");
    }

    [Fact]
    public void WorkstationEnums_ShouldRemainBackwardCompatibleForExistingMembers()
    {
        AssertEnumHasStableMembers<TradingAcceptanceGateStatusDto>(new Dictionary<string, int>
        {
            ["Ready"] = 0,
            ["ReviewRequired"] = 1,
            ["Blocked"] = 2,
            ["Unknown"] = 99
        });

        AssertEnumHasStableMembers<OperatorWorkItemKindDto>(new Dictionary<string, int>
        {
            ["PaperReplay"] = 0,
            ["PromotionReview"] = 1,
            ["BrokerageSync"] = 2,
            ["SecurityMasterCoverage"] = 3,
            ["ReconciliationBreak"] = 4,
            ["ReportPackApproval"] = 5,
            ["ProviderTrustGate"] = 6,
            ["ExecutionControl"] = 7,
            ["LedgerPeriodClose"] = 8,
            ["BrokerExecutionReconciliation"] = 9,
            ["RiskEscalationApproval"] = 13,
            ["PaymentApproval"] = 15,
            ["BackupRecovery"] = 14
        });

        AssertEnumHasStableMembers<OperatorWorkItemToneDto>(new Dictionary<string, int>
        {
            ["Info"] = 0,
            ["Success"] = 1,
            ["Warning"] = 2,
            ["Critical"] = 3
        });
    }

    [Fact]
    public void WorkstationPayloadShapes_ShouldAllowAdditiveOnlyChangesForCriticalPayloads()
    {
        var readinessShape = ExtractTopLevelProperties(CreateReadinessFixture());
        readinessShape.Should().Contain(new[]
        {
            "asOf", "activeSession", "sessions", "replay", "controls", "promotion", "trustGate", "brokerageSync",
            "workItems", "warnings", "overallStatus", "readyForPaperOperation", "readyForLiveOperation",
            "liveOperationBlockers", "liveOperationRequirements", "acceptanceGates", "reportPack", "evidenceCompleteness", "snapshotMaterializedAt", "snapshotVersion", "providerPromotionChecklist",
            "executionReconciliation"
        });

        var inboxShape = ExtractTopLevelProperties(CreateInboxFixture());
        inboxShape.Should().Contain(new[] { "asOf", "items", "criticalCount", "warningCount", "reviewCount", "summary", "workItems" });

        var replayShape = ExtractTopLevelProperties(CreateReplayFixture());
        replayShape.Should().Contain(new[]
        {
            "summary", "verifiedAt", "isConsistent", "mismatchReasons", "replaySource", "symbols",
            "verifiedFilledCount", "verifiedOrderCount", "verifiedLedgerEntriesCount", "comparedFillCount",
            "comparedOrderCount", "comparedLedgerEntryCount", "corruptLedgerEntryCount", "corruptLedgerEntryIds",
            "currentPortfolio", "replayPortfolio", "lastPersistedFillAt", "lastPersistedOrderUpdateAt",
            "verificationAuditId", "lastVerifiedAt"
        });
    }

    [Fact]
    public void WorkstationBootstrapContracts_ShouldUseCanonicalWorkspaceTypeNames()
    {
        // The workstation namespace spans Meridian.Contracts and Meridian.Contracts.Workflows.
        var contractTypes = new[] { typeof(WorkstationDataPayload), typeof(Meridian.Contracts.Domain.ProviderId), typeof(Meridian.Contracts.Api.UiApiRoutes) }
            .Select(static type => type.Assembly)
            .Distinct()
            .SelectMany(static assembly => assembly.GetTypes())
            .Where(static type => type.Namespace == typeof(WorkstationDataPayload).Namespace)
            .Select(static type => type.Name)
            .ToHashSet(StringComparer.Ordinal);

        contractTypes.Should().Contain([
            nameof(WorkstationStrategyPayload),
            nameof(WorkstationDataPayload),
            nameof(WorkstationAccountingPayload),
            nameof(WorkstationReportingPayload)
        ]);

        contractTypes.Should().NotContain([
            "WorkstationResearchPayload",
            "WorkstationDataOperationsPayload",
            "WorkstationGovernancePayload",
            "WorkstationGovernanceReportingPayload"
        ]);
    }

    [Property(MaxTest = 200)]
    public void Scenario_WorkstationJsonContracts_GeneratedOperatorWorkItemsRoundTripWithOptionalNulls(
        int kindSeed,
        int toneSeed,
        int optionalShapeSeed)
    {
        var kind = Pick(Enum.GetValues<OperatorWorkItemKindDto>(), kindSeed);
        var tone = Pick(Enum.GetValues<OperatorWorkItemToneDto>(), toneSeed);
        var workItemId = $"item-{Math.Abs((long)kindSeed) % 10_000}";
        var includeOptionalNulls = Math.Abs((long)optionalShapeSeed) % 2 == 0;
        var payload = new JsonObject
        {
            ["workItemId"] = workItemId,
            ["kind"] = kind.ToString(),
            ["label"] = $"Generated {kind}",
            ["detail"] = "Generated contract item",
            ["tone"] = tone.ToString(),
            ["createdAt"] = "2026-02-11T13:30:00+00:00",
            ["priorityScore"] = 42
        };

        if (includeOptionalNulls)
        {
            payload["runId"] = null;
            payload["workspace"] = "Trading";
            payload["targetRoute"] = null;
            payload["targetPageTag"] = "ProviderHealth";
            payload["scope"] = null;
            payload["priorityExplanation"] = null;
        }

        var item = JsonSerializer.Deserialize<OperatorWorkItemDto>(payload.ToJsonString(JsonOptions), JsonOptions);
        var roundTripped = JsonSerializer.Deserialize<OperatorWorkItemDto>(
            JsonSerializer.Serialize(item, JsonOptions),
            JsonOptions);

        roundTripped.Should().NotBeNull();
        roundTripped!.WorkItemId.Should().Be(workItemId);
        roundTripped.Kind.Should().Be(kind);
        roundTripped.Tone.Should().Be(tone);
        roundTripped.Title.Should().Be($"Generated {kind}");
        roundTripped.Description.Should().Be("Generated contract item");
        roundTripped.PriorityScore.Should().Be(42);
        if (includeOptionalNulls)
        {
            roundTripped.Workspace.Should().Be("Trading");
            roundTripped.TargetPageTag.Should().Be("ProviderHealth");
            roundTripped.RunId.Should().BeNull();
            roundTripped.TargetRoute.Should().BeNull();
        }
    }

    private static string[] ExtractTopLevelProperties<T>(T payload)
    {
        var node = JsonSerializer.SerializeToNode(payload, JsonOptions).AsObject();
        return node.Select(static kvp => kvp.Key).OrderBy(static x => x, StringComparer.Ordinal).ToArray();
    }

    private static TradingOperatorReadinessDto CreateReadinessFixture() => new(
        DateTimeOffset.UnixEpoch,
        ActiveSession: null,
        Sessions: [],
        Replay: null,
        Controls: new TradingControlReadinessDto(false, null, null, null, 0, 0, null),
        Promotion: null,
        TrustGate: new TradingTrustGateReadinessDto("dk1", "pending", false, true, "missing", null, null, null, 1, 0, 0, [], [], "pending"),
        BrokerageSync: null,
        WorkItems: [],
        Warnings: [])
    {
        OverallStatus = TradingAcceptanceGateStatusDto.ReviewRequired,
        ReadyForPaperOperation = false,
        AcceptanceGates = [],
        ReportPack = null,
        EvidenceCompleteness = null,
        SnapshotMaterializedAt = DateTimeOffset.UnixEpoch,
        SnapshotVersion = "v1"
    };

    private static OperatorInboxDto CreateInboxFixture() => new(DateTimeOffset.UnixEpoch, [], 0, 0, 0, "ok");

    private static PaperSessionReplayVerificationDto CreateReplayFixture() => new(
        Summary: new PaperSessionSummaryDto("session", "strategy", "name", 1_000m, DateTimeOffset.UnixEpoch, null, true),
        Symbols: [],
        ReplaySource: "DurableFillLog",
        IsConsistent: true,
        MismatchReasons: [],
        CurrentPortfolio: new ExecutionPortfolioSnapshotDto(1_000m, 1_000m, 0m, 0m, [], DateTimeOffset.UnixEpoch),
        ReplayPortfolio: new ExecutionPortfolioSnapshotDto(1_000m, 1_000m, 0m, 0m, [], DateTimeOffset.UnixEpoch),
        VerifiedAt: DateTimeOffset.UnixEpoch,
        ComparedFillCount: 0,
        ComparedOrderCount: 0,
        ComparedLedgerEntryCount: 0,
        CorruptLedgerEntryCount: 0,
        CorruptLedgerEntryIds: [],
        LastPersistedFillAt: null,
        LastPersistedOrderUpdateAt: null,
        VerificationAuditId: "audit-1");

    private static void AssertEnumHasStableMembers<TEnum>(IReadOnlyDictionary<string, int> stableMembers)
        where TEnum : struct, Enum
    {
        var actual = Enum.GetValues<TEnum>().ToDictionary(static v => v.ToString(), static v => Convert.ToInt32(v));
        foreach (var (name, numericValue) in stableMembers)
        {
            actual.Should().ContainKey(name);
            actual[name].Should().Be(numericValue);
        }
    }

    private static string BuildDescriptor(IEnumerable<Type> types)
    {
        var sb = new StringBuilder();
        foreach (var type in types.OrderBy(static t => t.FullName, StringComparer.Ordinal))
        {
            AppendSnapshotLine(sb, type.FullName!);
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                         .OrderBy(static p => p.Name, StringComparer.Ordinal))
            {
                AppendSnapshotLine(sb, $"{property.Name}:{property.PropertyType.FullName ?? property.PropertyType.Name}");
            }
        }

        return sb.ToString();
    }

    private static void AppendSnapshotLine(StringBuilder sb, string value)
        => sb.Append(value).Append('\n');

    private static string ComputeSha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static T Pick<T>(IReadOnlyList<T> values, int seed)
        => values[(int)(Math.Abs((long)seed) % values.Count)];
}
