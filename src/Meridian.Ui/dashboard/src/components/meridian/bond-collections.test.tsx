import { formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { fireEvent, render, screen, within } from "@testing-library/react";
import { describe, it, expect, vi } from "vitest";
import { AccountBondPlanningPanel } from "./account-bond-planning-panel";
import type { Snapshot } from "./bond-collection-model";
import type { captureBondMonitoring, getBondMonitoring } from "@/lib/api/bond-workflow.api";

function record(id: string, parent?: string): Snapshot {
    const scope = {
        tenantId: "tenant",
        companyId: "company",
        accountId: "account",
        bookId: "book",
        baseCurrency: "USD"
    };
    const coupon = {
        securityId: "US Treasury",
        currency: "USD",
        flowType: "Coupon",
        dueDate: "2026-10-10",
        obligationId: "coupon"
    };
    return {
        snapshotId: id,
        engineVersion: "v3",
        issues: [],
        watch: [],
        inputs: {
            runId: id,
            planningRunId: "plan",
            scope,
            previousSnapshotId: parent,
            correctionRationale: parent ? "Fee corrected" : null,
            recordedAtUtc: parent ? "2026-10-13T00:00:00Z" : "2026-10-12T00:00:00Z",
            obligations: [{ ...coupon, amount: "100" }],
            payments: [],
            allocations: [],
            observations: [],
            receiptRevisions: []
        },
        collections: [
            {
                ...coupon,
                expectedAmount: "100",
                grossCollected: "90",
                netCollected: parent ? "81" : "80",
                withholdingTax: "8",
                fees: parent ? "1" : "2",
                remainingAmount: "10",
                status: "Partial",
                ageDays: 2,
                revisedReceiptDate: "2026-10-14",
                includedInSpendableForecast: false,
                paymentVersionIds: [parent ? "payment-v2" : "payment-v1"]
            }
        ]
    };
}

async function open(history: typeof getBondMonitoring, capture: typeof captureBondMonitoring) {
    render(<AccountBondPlanningPanel accountId="account" history={history} capture={capture} />);
    fireEvent.change(screen.getByLabelText("Ledger book ID"), { target: { value: "book" } });
    fireEvent.click(screen.getByText("Load collection and watch history"));
    await screen.findByLabelText("Monitoring history");
}
function correct() {
    fireEvent.click(screen.getByText("Correct payment and watch evidence"));
    fireEvent.change(screen.getByLabelText("Monitoring correction rationale"), { target: { value: "Correct fee" } });
    fireEvent.click(screen.getByText("Review monitoring evidence"));
}
describe("Bond collection evidence", () => {
    it("explains returned gross and net and compares both payment versions", async () => {
        const first = record("first");
        const next = record("next", "first");
        next.inputs.payments = [
            {
                versionId: "payment-v2",
                amount: "81",
                currency: "USD",
                provenance: { evidence: { sourceReference: "advice-2" } }
            }
        ];
        await open(async () => [next, first], vi.fn());
        const inspector = screen.getByLabelText("Collection explanation");
        expect(inspector).toHaveTextContent(
            "Gross received USD 90. Withholding USD 8 · fees USD 1 · net received USD 81. Outstanding USD 10."
        );
        expect(inspector).toHaveTextContent("advice-2");
        expect(inspector).toHaveTextContent("Spendable forecast excluded");
        fireEvent.change(screen.getByLabelText("Compare with"), { target: { value: "first" } });
        const table = screen.getByLabelText("Compare payment versions");
        expect(table).toHaveTextContent("payment-v1");
        expect(table).toHaveTextContent("payment-v2");
        expect(screen.getByLabelText("Compare obligations")).toHaveTextContent("net received USD 80");
        fireEvent.change(screen.getByLabelText("Monitoring history"), { target: { value: "first" } });
        expect(inspector).toHaveTextContent("payment-v1");
    });
    it("keeps the draft when a newer parent appears after review", async () => {
        const first = record("first");
        const rows = [first];
        const capture = vi.fn();
        await open(async () => [...rows], capture);
        correct();
        const button = await screen.findByText("Confirm retention");
        rows.push(record("next", "first"));
        fireEvent.click(button);
        expect(await screen.findByText("Compare parent snapshots")).toBeInTheDocument();
        expect(screen.getByLabelText("Monitoring correction rationale")).toHaveValue("Correct fee");
        expect(screen.queryByText("Confirm retention")).toBeNull();
        expect(capture).not.toHaveBeenCalled();
    });
    it("blocks resubmission until scoped history recovers a lost response", async () => {
        const first = record("first");
        let saved: Snapshot | undefined;
        let offline = false;
        const history = vi.fn(async () => {
            if (offline) throw Error("offline");
            return saved ? [first, saved] : [first];
        });
        const capture = vi.fn<typeof captureBondMonitoring>(async (_book, _account, inputs) => {
            saved = { ...record("saved", "first"), inputs: { ...inputs, recordedAtUtc: "2026-10-15T12:34:00Z" } };
            offline = true;
            throw Error("connection lost");
        });
        await open(history, capture);
        correct();
        fireEvent.click(await screen.findByText("Confirm retention"));
        const retry = await screen.findByText("Check scoped history");
        expect(screen.queryByText("Confirm retention")).toBeNull();
        offline = false;
        fireEvent.click(retry);
        const recorded = formatTimestamp("2026-10-15T12:34:00Z", { precision: "millisecond" });
        expect(await screen.findByText("Retained snapshot saved · recorded " + recorded)).toBeInTheDocument();
        expect(history).toHaveBeenLastCalledWith(
            "book",
            "account",
            expect.objectContaining({ allowDevelopmentFallback: false })
        );
        expect(capture).toHaveBeenCalledOnce();
    });
    it("keeps an unavailable net distinct from a reported zero and rejects a scope override", async () => {
        const first = record("first");
        Object.assign(first.collections[0], { netCollected: null, fees: "0" });
        await open(async () => [first], vi.fn());
        expect(screen.getByLabelText("Collection explanation")).toHaveTextContent(
            "fees USD 0 · net received " + VALUE_STATE_LABELS.unavailable
        );
        fireEvent.click(screen.getByText("Correct payment and watch evidence"));
        fireEvent.change(screen.getByLabelText(/Evidence JSON with complete selected/), {
            target: { value: JSON.stringify({ previousSnapshotId: "other", payments: [] }) }
        });
        fireEvent.click(screen.getByText("Import into draft"));
        expect(screen.getByRole("alert")).toHaveTextContent("Check the JSON arrays");
    });
    it("supports structured payments, deductions and date revisions without JSON", async () => {
        await open(async () => [record("first")], vi.fn());
        fireEvent.click(screen.getByText("Correct payment and watch evidence"));
        const editor = within(screen.getByLabelText("Monitoring draft"));
        fireEvent.click(editor.getByText("Add payment"));
        fireEvent.change(editor.getByLabelText("Payment amount"), { target: { value: "80" } });
        fireEvent.click(editor.getByText("Add allocation"));
        expect(editor.getByLabelText("Net amount")).toHaveValue("80");
        fireEvent.change(editor.getByLabelText("Fees"), { target: { value: "2" } });
        fireEvent.click(editor.getByText("Revise receipt date"));
        expect(editor.getAllByLabelText("Source reference")).toHaveLength(3);
        const fill = (label: string, value: string) =>
            editor.getAllByLabelText(label).forEach((input) => fireEvent.change(input, { target: { value } }));
        fill("Revised receipt date", "2026-10-14");
        fill("Gross amount", "90");
        fill("Withholding tax", "8");
        fill("Settlement date", "2026-10-10");
        fill("Cash receipt date", "2026-10-10");
        fill("Source system", "Custodian");
        fill("Source reference", "advice-1");
        fill("Evidence URI", "evidence://evidence-vault/ev");
        fill("Document ID", "doc");
        fill("SHA-256", "a".repeat(64));
        fill("Reviewed by", "reviewer");
        fill("Reviewed at (UTC)", "2026-10-11T00:00:00Z");
        fill("Effective date", "2026-10-10");
        fill("Monitoring correction rationale", "New remittance advice");
        fireEvent.click(editor.getByText("Review monitoring evidence"));
        const review = await screen.findByLabelText("Retention review");
        expect(review).toHaveTextContent("gross USD 90 · withholding USD 8 · fees USD 2 · net USD 80");
        expect(review).toHaveTextContent("Revised to 2026-10-14");
        expect(review).toHaveTextContent("New remittance advice");
    });
});
