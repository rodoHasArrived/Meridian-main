# ADR-039: Intercompany Settlement and Netting of Confirmed Balances

**Status:** Accepted (2026-12-24); first increment implemented
**Date:** 2026-12-24
**Owner:** Accounting and Ledger
**Reviewed:** 2026-12-24
**Deciders:** repository owner (instruction of 2026-12-24 to implement the 2026-12-23 proposals)
**Supersedes:** None. It extends reciprocal balance confirmation (ADR-032, ADR-035) and works beside ADR-036.
**Superseded by:** None

## Context

Meridian accrues, confirms and eliminates intercompany due-to/due-from balances, but nothing pays them down or nets
them. An operator settling a loan or a fee balance writes two ordinary journals by hand, one per book. Nothing ties
those journals to the confirmed balance they clear, checks that they don't exceed it, or reports that the settled
balances still need confirming. Netting several pairs inside a group is also done by hand.

## Decision

1. **A settlement instruction settles a confirmed balance.**
   - It names a reciprocal balance confirmation, an amount, the settlement currency, a settlement date and, for each
     side, an offset account (cash, or a netting clearing account). At least one side names one, because a settlement
     is recognised in posted balances by the journal its draft becomes.
   - It pins the confirmation's exact version and balance digest, and each side's own confirmed posted balance
     (`ConfirmedSideDigest`).
   - It is refused unless:
     - both sides confirmed the balance;
     - the operator saw that confirmation version;
     - today's posted balances at the confirmed date still match;
     - the settlement date is on or after the confirmed date.
   - It is same-currency only. The settlement currency must be the agreement's transaction currency, and both books
     must be kept in it. Anything else is refused with that currency named, because cross-currency settlement realises
     FX, which needs its own decision.
   - A profile's outstanding instructions never exceed the confirmed balance being settled. An active (not rejected or
     cancelled) instruction is outstanding, whichever date's confirmation it was pinned to, until its settlement journals
     are among the journals behind that confirmed balance. The same balance confirmed at two dates is therefore settled
     once, and the remainder of a partial settlement can be settled once it is confirmed again. A settlement journal
     posts under its deterministic draft identity, so the test is exact. Both stores enforce the cap under the profile's
     write lock, as well as the service.
2. **Maker-checker per side.**
   - Each side approves through its own book. A caller who holds both books may approve both at once. The proposer
     never approves.
   - Rejection and cancellation need a reason. An approved instruction stands while either side has a live or
     posted settlement journal. Once no journal is in effect it can be cancelled with a reason, which frees its amount
     and clears its close finding.
   - The ledger decides whether a journal is in effect, not the draft's status: in each book, the posted journals that
     carry the settlement's transaction identity, with every correction that followed them, must net to zero. Reversing
     a reversal puts the settlement back into effect, so it blocks cancellation again.
   - Once a settlement is cancelled, the posting authority refuses every journal that would settle it, whatever the
     book's control mode. That covers a rejected draft that is resubmitted and a reversal of its reversal. A reversal
     that takes a settlement back always posts.
   - A draft already approved in journal review cannot be rejected there, so it is posted and reversed. A posted side
     that was rebooked cannot be unwound to nothing in the workbench, so that settlement is completed on both sides and
     its balance confirmed again.
   - Versions are append-only, and an identical retry of a request returns the retained step. A
     reused request identity with different terms is refused.
   - The final approval re-reads the confirmed balances and is refused if they moved.
3. **Approval prepares drafts and never posts.**
   - Once both sides approve, each side's draft is prepared through its own book and saved as an ordinary journal
     workbench draft. Each draft is balanced and clears the side's mapped intercompany receivable or payable against
     the side's offset account. It carries the profile's agreement, mapping, binding and transaction identities.
   - Drafts enter ordinary maker-checker review, and nothing is submitted, approved or posted by this path.
   - A settlement journal creates no counterpart proposal in the other book. Each side already has its own approved
     draft, and a mirrored one would clear the balance twice. A side with no offset account is prepared
     by hand with the exact transaction reference that the settlement reports for it; the posting authority refuses a
     reference that uses the settlement prefix in any other form.
   - The approval endpoint prepares the drafts for the sides the caller holds. A drafting refusal, such as no open
     period, is reported and never undoes the approval. The other company prepares its own side through the drafts
     route.
   - Before drafting a side, that side's own posted balance at the confirmed date is compared with its pinned side
     digest. The other side posting its settlement first never blocks this side; a restatement of this side's
     confirmed balance does. A side without an offset account is reported and left to the workbench.
4. **Netting needs a reviewed opt-in per profile.**
   - A netting permission is a tenant-scoped record for one approved accounting profile. One person proposes it with a
     reason and someone else approves it; it can be rejected or disabled with a reason. Only one is open per profile.
   - This is the least invasive place for the opt-in: it changes neither the legal agreement terms nor the reviewed
     profile revision.
5. **A netting run nets confirmed balances or refuses the whole run.**
   - The run names at least two profiles, one date and one clearing account per book. It is refused, with no partial
     result, when any profile:
     - lacks an active netting permission;
     - has no confirmed balance at the date;
     - has balances that moved since confirmation;
     - already has an outstanding settlement, on any date's confirmation;
     - is in a different currency from the others, or has a book not kept in that currency;
     - has a book with no clearing account.
   - It computes each entity's net position (the positions sum to zero) and deterministic net transfers from net payers
     to net receivers. Largest positions are matched first, and ties break on entity identity.
   - The run is retained once, with a digest of its inputs and results. It proposes one settlement instruction per pair
     that clears the pair against each book's clearing account. Those instructions are approved and drafted like any
     other. Instruction and run identities derive from the request, so a retry never proposes twice. A run interrupted
     before it was retained is completed only with the same terms and every profile it already proposed. A preview
     computes the run and retains nothing.
6. **Close.**
   - While an approved settlement dated on or before the as-of date has not been followed by a fresh confirmation of
     the current balances, the confirmation summary reports `SettledAwaitingConfirmation`. That finding is added beside
     any `BalancesChanged` finding, never instead of it.
   - It is advisory. A confirmation close policy (ADR-032) may name `settled-awaiting-confirmation` as blocking. Without
     an active policy, close readiness is unchanged.

## Consequences

- A settlement is traceable from the confirmed balance to both draft journals. It can never exceed that balance, and it
  is reported until both sides confirm what is left.
- No review, posting or authorization control is weakened. Approval of a settlement is not approval of its journals.
- Bank and treasury integration, payment files and cash matching remain outside this slice. The offset account is named
  by the operator.

## Implementation

| Area | Location |
|---|---|
| Contracts and store contract | `src/Meridian.Contracts/Ledger/IntercompanySettlementDtos.cs` |
| Pure rules | `src/Meridian.FinancialOperations/Intercompany/IntercompanySettlementRules.cs` |
| Service and netting | `src/Meridian.FinancialOperations/Intercompany/IntercompanySettlementService.cs` |
| Draft preparation | `src/Meridian.FinancialOperations/Intercompany/IntercompanySettlementDraftService.cs` |
| Confirmation finding | `IntercompanyBalanceConfirmationService.SummaryAsync`, `IntercompanyConfirmationClosePolicyRules` |
| Stores and migration | `src/Meridian.Storage/Ledger/*IntercompanySettlementStore*.cs`, `V_ledger_094__intercompany_settlement_instructions.sql` |
| Routes | `src/Meridian.Ui.Shared/Endpoints/IntercompanySettlementEndpoints.cs`, constants in `UiApiRoutes` |
| Browser | `accounting-screen.entity-settlements.tsx`, shown under reciprocal balance confirmation |
| Desktop | `WorkstationIntercompanyAgreementApiClient.Settlements.cs`, `IntercompanyBalanceConfirmationWorkspace.Settlements.cs`, `IntercompanyBalanceConfirmationControl.xaml` |
| Tests | `IntercompanySettlementRulesTests`, `IntercompanySettlementServiceTests`, `IntercompanySettlementDraftServiceTests`, `IntercompanySettlementStoreTests` (file and PostgreSQL), `accounting-screen.entity-settlements.test.tsx`, `IntercompanyBalanceConfirmationWorkspaceTests.Settlements`, `WorkstationIntercompanyAgreementApiClientTests.Settlements` |

Routes:

- `GET|POST /api/ledger/intercompany/settlements`, `GET /api/ledger/intercompany/settlements/{instructionId}`
- `POST /api/ledger/intercompany/settlements/{instructionId}/actions`, `POST …/{instructionId}/drafts`
- `GET|POST /api/ledger/intercompany/settlements/netting-permissions`, `POST …/netting-permissions/{permissionId}/actions`
- `POST /api/ledger/intercompany/settlements/netting-runs`, `POST …/netting-runs/preview`, `GET …/netting-runs/{runId}`

## Not in this slice

- Netting screens. Netting permissions and runs are served over the routes above, and both workstations show the
  instructions a run proposes; neither workstation proposes a permission or starts a run yet.
- Cross-currency settlement and FX realisation.
- Bank, treasury or payment-file integration, and matching the net transfers to cash movements.
- Netting terms declared on the legal agreement. The reviewed netting permission is the opt-in.
- Settlement of a cross-tenant balance, which the profile model does not allow.
