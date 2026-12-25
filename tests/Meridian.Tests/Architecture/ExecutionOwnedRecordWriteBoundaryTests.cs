using System.Reflection;
using System.Reflection.Emit;
using FluentAssertions;
using Meridian.Execution.Events;
using Meridian.Execution.Services;
using Xunit;

namespace Meridian.Tests.Architecture;

/// <summary>
/// W11-EXEC-001 dependency check: projects outside the Trading and Execution context must not
/// write execution-owned durable records directly. The check reads compiled IL, so it sees calls
/// through interfaces, concrete stores, lambdas and async state machines alike, and it cannot be
/// fooled by naming.
/// <para>
/// Execution-owned records, and the members that write them, are listed in
/// <see cref="ExecutionOwnedWrites"/>: paper-session fills, orders, settlements, splits and ledger
/// journals; trade-fill ledger handoff acceptance and failure retention; broker reconciliation
/// reports; brokerage order recovery; and the execution journal. Constructing a store or reading
/// from it is not a write: composition roots build stores, and read models read them.
/// </para>
/// <para>
/// Existing direct writers are a ratchet, not an endorsement: each is listed in
/// <see cref="KnownDirectWriters"/> until it moves behind an execution-owned service. A new
/// direct write fails the check; removing one fails it too, so the list only shrinks. A type
/// outside Execution that implements or derives from a listed store also fails the check: its own
/// body would write the record without calling any listed member.
/// </para>
/// <para>
/// The execution audit trail (<see cref="ExecutionAuditTrailService.RecordAsync(ExecutionAuditEntry, CancellationToken)"/>)
/// is deliberately not in <see cref="ExecutionOwnedWrites"/>. Its callers in Strategies and
/// Ui.Shared mostly record governance actions (promotions, risk-rule changes, approvals) rather
/// than order or fill state, and whether those must route through an execution-owned service is a
/// domain decision W11-EXEC-001 has not made. Until it does, the audit trail is pinned separately
/// in <see cref="KnownAuditTrailWriters"/>: a new caller fails that check and must be reviewed,
/// but the current callers are not counted as boundary violations.
/// </para>
/// </summary>
public sealed class ExecutionOwnedRecordWriteBoundaryTests
{
    private static readonly (Type Owner, string[] Members)[] ExecutionOwnedWrites =
    [
        (typeof(IPaperSessionStore),
        [
            nameof(IPaperSessionStore.SaveSessionMetadataAsync),
            nameof(IPaperSessionStore.AppendFillAsync),
            nameof(IPaperSessionStore.TryAppendFillAsync),
            nameof(IPaperSessionStore.MarkFillAppliedAsync),
            nameof(IPaperSessionStore.AppendOrderUpdateAsync),
            nameof(IPaperSessionStore.AppendJournalBatchAsync),
            nameof(IPaperSessionStore.SaveLedgerJournalAsync),
            nameof(IPaperSessionStore.TryAppendSettlementAsync),
            nameof(IPaperSessionStore.TryAppendSplitAsync),
        ]),
        (typeof(ITradeFillPostingStore),
        [
            nameof(ITradeFillPostingStore.AcceptAsync),
            nameof(ITradeFillPostingStore.MarkPostedAsync),
            nameof(ITradeFillPostingStore.RecordFailureAsync),
        ]),
        (typeof(ITradeFillHandoffFailureStore),
        [
            nameof(ITradeFillHandoffFailureStore.RetainAsync),
            nameof(ITradeFillHandoffFailureStore.MarkReplayedAsync),
        ]),
        (typeof(IReconciliationReportStore), [nameof(IReconciliationReportStore.AppendAsync)]),
        (typeof(FileBrokerageOrderRecoveryStore),
        [
            nameof(FileBrokerageOrderRecoveryStore.Save),
            nameof(FileBrokerageOrderRecoveryStore.RequireRecovery),
            nameof(FileBrokerageOrderRecoveryStore.TryCompact),
        ]),
        (typeof(ExecutionJournal), [nameof(ExecutionJournal.AppendAsync), nameof(ExecutionJournal.AppendConditionAsync)]),
    ];

    /// <summary>
    /// Direct writes that predate this check, as "writing type -> owner.member". Moving them behind
    /// an execution-owned service is W11-EXEC-001 follow-up work, not a rule this check decides.
    /// </summary>
    private static readonly string[] KnownDirectWriters =
    [
        // The journal/notification worker appends broker activity, fills, cursors and webhook
        // delivery attempts to the execution journal from the workstation host.
        "Meridian.Ui.Shared.Services.ExecutionWorkflowWorker -> ExecutionJournal.AppendAsync",
    ];

    /// <summary>The execution audit trail's write members; see the class remarks for why they are pinned apart.</summary>
    private static readonly (Type Owner, string[] Members)[] AuditTrailWrites =
    [
        (typeof(ExecutionAuditTrailService), [nameof(ExecutionAuditTrailService.RecordAsync)]),
    ];

    /// <summary>
    /// Types in Strategies and Ui.Shared that append to the execution audit trail today, as
    /// "writing type -> owner.member". Pinned so a new caller is a reviewed decision, pending the
    /// W11-EXEC-001 ruling on whether governance entries belong behind an execution-owned seam.
    /// </summary>
    private static readonly string[] KnownAuditTrailWriters =
    [
        // The live engine and its run sessions record run lifecycle and fill-delivery failures
        // under the "Execution" category: the strongest candidates to move behind an
        // execution-owned seam once W11-EXEC-001 decides.
        "Meridian.Strategies.Live.LiveStrategyRunSession -> ExecutionAuditTrailService.RecordAsync",
        "Meridian.Strategies.Live.LiveTradingEngine -> ExecutionAuditTrailService.RecordAsync",
        // Governance actions: promotion decisions, operator execution commands and risk-rule changes.
        "Meridian.Strategies.Services.PromotionService -> ExecutionAuditTrailService.RecordAsync",
        "Meridian.Ui.Shared.Endpoints.ExecutionEndpoints -> ExecutionAuditTrailService.RecordAsync",
        "Meridian.Ui.Shared.Services.RiskRuleRuntimeService -> ExecutionAuditTrailService.RecordAsync",
    ];

    private static readonly string[] OutsideProjects = ["Meridian.Strategies", "Meridian.Ui.Shared"];

    private static readonly Lazy<OpCode[]> OneByteOpCodes = new(() => BuildOpCodeTable(twoByte: false));
    private static readonly Lazy<OpCode[]> TwoByteOpCodes = new(() => BuildOpCodeTable(twoByte: true));

    [Fact]
    public void ProjectsOutsideExecution_WriteNoExecutionOwnedRecordsBeyondTheKnownWriters()
    {
        var writes = OutsideProjects
            .SelectMany(static name => FindWrites(Assembly.Load(name), ExecutionOwnedWrites))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        writes.Should().Equal(
            KnownDirectWriters.Order(StringComparer.Ordinal),
            "Strategies and Ui.Shared reach execution state through the OMS, execution services and read models; "
                + "a new direct write needs an execution-owned seam, and a removed one should leave the known list. Found: "
                + string.Join(", ", writes));
    }

    [Fact]
    public void ProjectsOutsideExecution_ImplementNoExecutionOwnedStore()
    {
        var implementations = OutsideProjects
            .SelectMany(static name => Assembly.Load(name).GetTypes())
            .SelectMany(static type => ExecutionOwnedWrites
                .Where(write => write.Owner != type && write.Owner.IsAssignableFrom(type))
                .Select(write => $"{type.FullName} : {write.Owner.Name}"))
            .Order(StringComparer.Ordinal)
            .ToArray();

        implementations.Should().BeEmpty(
            "an execution-owned store implemented outside Execution writes the record in its own body, "
                + "which the call scan cannot see");
    }

    [Fact]
    public void ProjectsOutsideExecution_AppendToTheExecutionAuditTrailOnlyFromTheKnownWriters()
    {
        var writes = OutsideProjects
            .SelectMany(static name => FindWrites(Assembly.Load(name), AuditTrailWrites))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        writes.Should().Equal(
            KnownAuditTrailWriters.Order(StringComparer.Ordinal),
            "a new execution audit-trail writer outside Execution is a W11-EXEC-001 ownership decision; "
                + "a removed one should leave the known list. Found: " + string.Join(", ", writes));
    }

    [Fact]
    public void Scanner_FindsTheWritesExecutionItselfMakes()
    {
        // Positive control: a scanner that resolves nothing would pass the boundary check vacuously.
        var writes = FindWrites(typeof(ExecutionJournal).Assembly, ExecutionOwnedWrites);

        writes.Should().Contain(static write => write.EndsWith("-> IPaperSessionStore.AppendFillAsync", StringComparison.Ordinal)
            || write.EndsWith("-> IPaperSessionStore.TryAppendFillAsync", StringComparison.Ordinal));
        writes.Should().Contain(static write => write.EndsWith("-> ITradeFillPostingStore.AcceptAsync", StringComparison.Ordinal));
    }

    private static IReadOnlyList<string> FindWrites(Assembly assembly, (Type Owner, string[] Members)[] ownedWrites)
    {
        var found = new List<string>();
        var unresolved = new List<string>();
        foreach (var type in assembly.GetTypes())
        {
            const BindingFlags all = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static
                | BindingFlags.Public | BindingFlags.NonPublic;
            var methods = type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all));
            foreach (var method in methods)
            {
                var il = method.GetMethodBody()?.GetILAsByteArray();
                if (il is null)
                    continue;

                foreach (var token in MethodTokens(il))
                {
                    MethodBase? target;
                    try
                    {
                        target = method.Module.ResolveMethod(
                            token,
                            type.IsGenericType ? type.GetGenericArguments() : null,
                            method.IsGenericMethod ? method.GetGenericArguments() : null);
                    }
                    catch (Exception ex) when (ex is ArgumentException or TypeLoadException or MissingMethodException)
                    {
                        unresolved.Add($"{type.FullName}.{method.Name}: {ex.GetType().Name}");
                        continue;
                    }

                    if (target?.DeclaringType is not { } declaring)
                        continue;

                    foreach (var (owner, members) in ownedWrites)
                    {
                        if (members.Contains(target.Name, StringComparer.Ordinal) && owner.IsAssignableFrom(declaring))
                            found.Add($"{OutermostType(type).FullName} -> {owner.Name}.{target.Name}");
                    }
                }
            }
        }

        unresolved.Should().BeEmpty("an unresolved call could hide a write from {0}", assembly.GetName().Name);
        return found;
    }

    /// <summary>Attributes compiler-generated closures and state machines to the type that wrote them.</summary>
    private static Type OutermostType(Type type)
    {
        while (type.DeclaringType is { } declaring)
            type = declaring;
        return type;
    }

    /// <summary>Metadata tokens of every method operand (call, callvirt, newobj, ldftn, ldvirtftn, jmp).</summary>
    private static IEnumerable<int> MethodTokens(byte[] il)
    {
        var position = 0;
        while (position < il.Length)
        {
            var opCode = il[position] == 0xFE
                ? TwoByteOpCodes.Value[il[++position]]
                : OneByteOpCodes.Value[il[position]];
            position++;

            switch (opCode.OperandType)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    position += 1;
                    break;
                case OperandType.InlineVar:
                    position += 2;
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    position += 8;
                    break;
                case OperandType.InlineSwitch:
                    position += 4 + (BitConverter.ToInt32(il, position) * 4);
                    break;
                case OperandType.InlineMethod:
                    yield return BitConverter.ToInt32(il, position);
                    position += 4;
                    break;
                default:
                    position += 4;
                    break;
            }
        }
    }

    private static OpCode[] BuildOpCodeTable(bool twoByte)
    {
        var table = new OpCode[0x100];
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.GetValue(null) is not OpCode opCode)
                continue;

            var value = unchecked((ushort)opCode.Value);
            if ((opCode.Size == 2) == twoByte)
                table[value & 0xFF] = opCode;
        }

        return table;
    }
}
