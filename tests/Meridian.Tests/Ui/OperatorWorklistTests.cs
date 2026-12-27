using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Services;
using Meridian.Ui.Shared.Workflows;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Saved operator worklists: the evaluator narrows the permission-filtered inbox and explains how,
/// and the store keeps each operator's definitions durable, revisioned and readable across host versions.
/// </summary>
public sealed class OperatorWorklistTests : IDisposable
{
    private static readonly DateTimeOffset AsOf = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", "operator-worklists", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void Evaluate_NarrowsTheVisibleInboxAndExplainsEachCriterion()
    {
        var inbox = Inbox(
            Item("break-old", OperatorWorkItemKindDto.ReconciliationBreak, OperatorWorkItemToneDto.Critical, hoursAgo: 30, workspace: "Accounting", label: "Cash break on fund A"),
            Item("break-new", OperatorWorkItemKindDto.ReconciliationBreak, OperatorWorkItemToneDto.Warning, hoursAgo: 2, workspace: "accounting", label: "Position break on fund A"),
            Item("break-info", OperatorWorkItemKindDto.ReconciliationBreak, OperatorWorkItemToneDto.Info, hoursAgo: 1, workspace: "Accounting", label: "Resolved break on fund A"),
            Item("close", OperatorWorkItemKindDto.LedgerPeriodClose, OperatorWorkItemToneDto.Critical, hoursAgo: 1, workspace: "Accounting", label: "Close November"),
            Item("promo", OperatorWorkItemKindDto.PromotionReview, OperatorWorkItemToneDto.Critical, hoursAgo: 1, workspace: "Strategy", label: "Promote momentum on fund A"));

        var criteria = OperatorWorklistEvaluator.Normalize(new OperatorWorklistCriteriaDto(
            Kinds: ["reconciliationbreak"],
            MinimumTone: OperatorWorkItemToneDto.Warning,
            Workspaces: ["ACCOUNTING"],
            TextContains: "fund a",
            MaxAgeHours: 48,
            Sort: "newest"));

        var result = OperatorWorklistEvaluator.Evaluate(inbox, criteria);

        criteria.Kinds.Should().Equal("ReconciliationBreak");
        criteria.Sort.Should().Be(OperatorWorklistEvaluator.SortNewest);
        result.VisibleInboxCount.Should().Be(5);
        result.MatchedCount.Should().Be(2);
        result.Items.Select(static item => item.WorkItemId).Should().Equal("break-new", "break-old");
        result.Criteria.Select(static effect => (effect.Criterion, effect.ExcludedCount)).Should().Equal(
            ("Kinds", 2),
            ("MinimumTone", 1),
            ("Workspaces", 0),
            ("MaxAgeHours", 0),
            ("TextContains", 0));
        result.Authority.Should().Contain("does not change");
    }

    [Fact]
    public void Evaluate_AppliesMaximumAgeAgainstTheInboxClock()
    {
        var inbox = Inbox(
            Item("fresh", OperatorWorkItemKindDto.RunEvidenceGap, OperatorWorkItemToneDto.Warning, hoursAgo: 23),
            Item("stale", OperatorWorkItemKindDto.RunEvidenceGap, OperatorWorkItemToneDto.Warning, hoursAgo: 25));

        var result = OperatorWorklistEvaluator.Evaluate(inbox, OperatorWorklistEvaluator.Normalize(new OperatorWorklistCriteriaDto(MaxAgeHours: 24)));

        result.Items.Select(static item => item.WorkItemId).Should().Equal("fresh");
    }

    [Theory]
    [InlineData("NotAKind", null, null, "not a work-item kind")]
    [InlineData("4", null, null, "not a work-item kind")]
    [InlineData(null, 0, null, "between 1 and 2160 hours")]
    [InlineData(null, 2161, null, "between 1 and 2160 hours")]
    [InlineData(null, null, "Alphabetical", "Sort must be one of")]
    public void Normalize_RefusesCriteriaTheHostCannotApply(string? kind, int? maxAgeHours, string? sort, string expected)
    {
        var criteria = new OperatorWorklistCriteriaDto(
            Kinds: kind is null ? null : [kind],
            MaxAgeHours: maxAgeHours,
            Sort: sort);

        var act = () => OperatorWorklistEvaluator.Normalize(criteria);

        act.Should().Throw<OperatorWorklistException>()
            .Where(ex => ex.Code == "invalid_criteria" && ex.StatusCode == 400)
            .WithMessage($"*{expected}*");
    }

    [Fact]
    public async Task Store_RestoresEverySavedSettingAfterRestart()
    {
        var clock = new FakeTimeProvider(AsOf);
        var store = NewStore(clock);
        var created = await store.CreateAsync("tenant|company|alice", new OperatorWorklistSaveRequest(
            "  Close blockers  ",
            "Breaks that hold the November close",
            new OperatorWorklistCriteriaDto(
                Kinds: ["ReconciliationBreak", "LedgerPeriodClose"],
                MinimumTone: OperatorWorkItemToneDto.Warning,
                Workspaces: ["Accounting"],
                TextContains: "November",
                MaxAgeHours: 72,
                Sort: "Oldest")));

        var restarted = NewStore(clock);
        var restored = await restarted.GetAsync("tenant|company|alice", created.WorklistId);

        restored.Should().NotBeNull();
        restored!.Name.Should().Be("Close blockers");
        restored.Description.Should().Be("Breaks that hold the November close");
        restored.Revision.Should().Be(1);
        restored.SchemaVersion.Should().Be(OperatorWorklistEvaluator.SchemaVersion);
        restored.CreatedAt.Should().Be(AsOf);
        restored.Compatibility.Should().BeEmpty();
        restored.Criteria.Kinds.Should().Equal("ReconciliationBreak", "LedgerPeriodClose");
        restored.Criteria.MinimumTone.Should().Be(OperatorWorkItemToneDto.Warning);
        restored.Criteria.Workspaces.Should().Equal("Accounting");
        restored.Criteria.TextContains.Should().Be("November");
        restored.Criteria.MaxAgeHours.Should().Be(72);
        restored.Criteria.Sort.Should().Be("Oldest");
    }

    [Fact]
    public async Task Store_KeepsEachOperatorsWorklistsIndependent()
    {
        var store = NewStore();
        var alice = await store.CreateAsync("t|c|alice", Request("Mine"));
        await store.CreateAsync("t|c|bob", Request("Mine"));

        (await store.ListAsync("t|c|alice")).Should().ContainSingle().Which.WorklistId.Should().Be(alice.WorklistId);
        (await store.GetAsync("t|c|bob", alice.WorklistId)).Should().BeNull();

        var bobEdit = () => store.UpdateAsync("t|c|bob", alice.WorklistId, Request("Taken", expectedRevision: 1));
        (await bobEdit.Should().ThrowAsync<OperatorWorklistException>()).Which.Code.Should().Be("not_found");
    }

    [Fact]
    public async Task Store_RefusesConcurrentEditsWithAnExplicitRevisionConflict()
    {
        var store = NewStore();
        var created = await store.CreateAsync("t|c|alice", Request("Desk"));
        var first = await store.UpdateAsync("t|c|alice", created.WorklistId, Request("Desk", expectedRevision: 1, minimumTone: OperatorWorkItemToneDto.Critical));
        first.Revision.Should().Be(2);

        var stale = () => store.UpdateAsync("t|c|alice", created.WorklistId, Request("Desk (other tab)", expectedRevision: 1));
        var conflict = (await stale.Should().ThrowAsync<OperatorWorklistException>()).Which;
        conflict.Code.Should().Be("stale_revision");
        conflict.StatusCode.Should().Be(409);
        conflict.CurrentRevision.Should().Be(2);

        var staleDelete = () => store.DeleteAsync("t|c|alice", created.WorklistId, expectedRevision: 1);
        (await staleDelete.Should().ThrowAsync<OperatorWorklistException>()).Which.Code.Should().Be("stale_revision");

        var kept = await store.GetAsync("t|c|alice", created.WorklistId);
        kept!.Name.Should().Be("Desk");
        kept.Criteria.MinimumTone.Should().Be(OperatorWorkItemToneDto.Critical);
    }

    [Fact]
    public async Task Store_RefusesDuplicateNamesBuiltInEditsAndRevisionsOnCreate()
    {
        var store = NewStore();
        await store.CreateAsync("t|c|alice", Request("Desk"));

        var duplicate = () => store.CreateAsync("t|c|alice", Request("DESK"));
        (await duplicate.Should().ThrowAsync<OperatorWorklistException>()).Which.Code.Should().Be("duplicate_name");

        var builtIn = () => store.UpdateAsync("t|c|alice", "builtin-needs-attention", Request("Mine", expectedRevision: 0));
        (await builtIn.Should().ThrowAsync<OperatorWorklistException>()).Which.Code.Should().Be("built_in_read_only");

        var withRevision = () => store.CreateAsync("t|c|alice", Request("Other", expectedRevision: 3));
        (await withRevision.Should().ThrowAsync<OperatorWorklistException>()).Which.Code.Should().Be("revision_not_expected");
    }

    [Fact]
    public async Task Store_ReportsRetiredKindsAndUnrecognizedFieldsWithoutWideningTheWorklist()
    {
        var path = Path.Combine(_root, "workstation", "operators", "worklists.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, """
            {
              "version": 1,
              "worklists": [
                {
                  "operatorKey": "t|c|alice",
                  "worklistId": "wl-legacy",
                  "name": "Legacy",
                  "description": null,
                  "criteria": {
                    "kinds": [ "ManualJournalApproval" ],
                    "minimumTone": "Severe",
                    "sort": "Priority",
                    "assignedToMe": true
                  },
                  "revision": 4,
                  "schemaVersion": 0,
                  "createdAt": "2026-01-01T00:00:00+00:00",
                  "updatedAt": "2026-02-01T00:00:00+00:00"
                }
              ]
            }
            """);
        var store = NewStore();

        var legacy = await store.GetAsync("t|c|alice", "wl-legacy");

        legacy.Should().NotBeNull();
        legacy!.Compatibility.Select(static notice => (notice.Field, notice.Outcome)).Should().BeEquivalentTo(
        [
            ("kinds", OperatorWorklistEvaluator.OutcomeKindRetired),
            ("minimumTone", OperatorWorklistEvaluator.OutcomeFieldNotRecognized),
            ("assignedToMe", OperatorWorklistEvaluator.OutcomeFieldNotRecognized)
        ]);
        legacy.Criteria.Kinds.Should().Equal("ManualJournalApproval");

        var result = OperatorWorklistEvaluator.Evaluate(
            Inbox(Item("any", OperatorWorkItemKindDto.ReconciliationBreak, OperatorWorkItemToneDto.Critical, hoursAgo: 1)),
            legacy.Criteria,
            worklist: legacy);
        result.MatchedCount.Should().Be(0, "a worklist that names only retired kinds must not widen to every kind");
        result.Compatibility.Should().HaveCount(3);

        // Loading never rewrites the retained definition.
        (await File.ReadAllTextAsync(path)).Should().Contain("assignedToMe");

        // An explicit revision replaces it and clears the notices.
        var revised = await store.UpdateAsync("t|c|alice", "wl-legacy", Request("Legacy", expectedRevision: 4));
        revised.Revision.Should().Be(5);
        revised.SchemaVersion.Should().Be(OperatorWorklistEvaluator.SchemaVersion);
        revised.Compatibility.Should().BeEmpty();
    }

    [Fact]
    public async Task Store_RefusesASnapshotWrittenByANewerHost()
    {
        var path = Path.Combine(_root, "workstation", "operators", "worklists.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const string newer = """{ "version": 2, "worklists": [] }""";
        await File.WriteAllTextAsync(path, newer);

        var act = () => NewStore().ListAsync("t|c|alice");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*version 2 is not supported*");
        (await File.ReadAllTextAsync(path)).Should().Be(newer);
    }

    private FileOperatorWorklistStore NewStore(TimeProvider? clock = null) =>
        new(_root, NullLogger<FileOperatorWorklistStore>.Instance, clock);

    private static OperatorWorklistSaveRequest Request(
        string name,
        long? expectedRevision = null,
        OperatorWorkItemToneDto? minimumTone = null) =>
        new(name, null, new OperatorWorklistCriteriaDto(MinimumTone: minimumTone), expectedRevision);

    private static OperatorInboxDto Inbox(params OperatorWorkItemDto[] items) =>
        new(AsOf, items, 0, 0, 0, "test inbox");

    private static OperatorWorkItemDto Item(
        string id,
        OperatorWorkItemKindDto kind,
        OperatorWorkItemToneDto tone,
        int hoursAgo,
        string? workspace = null,
        string? label = null) =>
        new(id, kind, label ?? id, $"{id} detail", tone, AsOf.AddHours(-hoursAgo), Workspace: workspace);
}
