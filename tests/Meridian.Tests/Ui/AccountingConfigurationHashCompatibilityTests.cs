using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

/// <summary>
/// <c>AccountingRuleVersionDto.Contributors</c> was added after audit markers were already being
/// recorded. A pending marker written before the upgrade holds hashes of rule versions serialized
/// without that property; if the reloaded workspace digested differently, recovery would match
/// neither hash and block every later configuration write.
/// </summary>
public sealed class AccountingConfigurationHashCompatibilityTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public void AVersionWithNoContributors_DigestsAsTheVersionsDidBeforeTheFieldExisted()
    {
        var workspace = Workspace(contributors: []);

        Hash(workspace).Should().Be(LegacyHash(workspace),
            "a marker recorded before the upgrade must still match the reloaded workspace");
    }

    [Fact]
    public void RecordedContributors_StillChangeTheDigest()
    {
        Hash(Workspace(contributors: ["second-editor"]))
            .Should().NotBe(Hash(Workspace(contributors: [])),
                "a recorded contributor is a change to the configuration the audit chain must cover");
    }

    private static AccountingConfigurationWorkspaceDto Workspace(IReadOnlyList<string> contributors)
        => new(
            "fund-alpha",
            null,
            default,
            "1",
            At,
            [],
            [],
            [],
            [
                new PostingRuleDto("rule-interest", "Interest accrual", "InterestAccrual", "template-interest")
                {
                    Versions =
                    [
                        new AccountingRuleVersionDto("v1", At, "analyst", "Initial version", Contributors: contributors)
                    ]
                }
            ],
            [],
            []);

    private static string Hash(AccountingConfigurationWorkspaceDto workspace)
        => (string)Private("Hash").Invoke(null, [workspace])!;

    /// <summary>The digest an earlier build computed: the same projection, with no Contributors key.</summary>
    private static string LegacyHash(AccountingConfigurationWorkspaceDto workspace)
    {
        var durable = (AccountingConfigurationWorkspaceDto)Private("Durable").Invoke(null, [workspace])!;
        var node = JsonSerializer.SerializeToNode(durable)!;
        foreach (var rule in node["PostingRules"]!.AsArray())
        {
            foreach (var version in rule!["Versions"]!.AsArray())
            {
                version!.AsObject().Remove("Contributors");
            }
        }

        var canonical = (JsonNode?)Private("CanonicalizeJson").Invoke(null, [node]);
        return Sha256Digest.ComputeUtf8(canonical?.ToJsonString() ?? "null");
    }

    private static MethodInfo Private(string name)
        => typeof(AccountingConfigurationService).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)
           ?? throw new InvalidOperationException($"AccountingConfigurationService.{name} was not found.");
}
