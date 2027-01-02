import { exactDecimalText, parseExactDecimal } from "@/lib/exact-financial-value";
import { planningId, type Collection, type Snapshot } from "./bond-collection-model";

const keys = [
    "expectedAmount",
    "grossCollected",
    "withholdingTax",
    "fees",
    "netCollected",
    "remainingAmount"
] as const;

export function displayChange(coefficient: bigint) {
    return exactDecimalText({ coefficient, scale: 28 }).replace(/0+$/, "").replace(/\.$/, "");
}

function read(row: Collection) {
    const amounts: bigint[] = [];
    for (const key of keys) {
        const raw = row[key];
        if (typeof raw !== "string" || !/^-?\d{1,29}(?:\.\d{1,28})?$/.test(raw)) return null;
        const parsed = parseExactDecimal(raw);
        if (!parsed) return null;
        amounts.push(parsed.coefficient * 10n ** BigInt(28 - parsed.scale));
    }
    const [expected, gross, tax, fees, net, due] = amounts;
    if (
        fees < 0n ||
        tax < 0n ||
        (gross !== 0n && (expected < 0n ? gross > 0n || gross < expected : gross < 0n || gross > expected))
    )
        return null;
    return {
        expected,
        gross,
        tax,
        fees,
        net,
        due,
        cashGap: net - gross + tax + fees,
        dueGap: due - expected + gross
    };
}

function index(snapshot: Snapshot) {
    const rows = new Map<string, Collection | null>();
    for (const row of snapshot.collections)
        rows.set(row.obligationId, rows.has(row.obligationId) ? null : row);
    return rows;
}

function same(a?: string, b?: string) {
    return typeof a === "string" && !!a.trim() && a === b;
}

function compare(id: string, left?: Collection | null, right?: Collection | null) {
    if (!id?.trim() || !left || !right)
        return { id, reason: "Missing or duplicate obligation. Check both versions." };
    if (
        !same(left.securityId, right.securityId) ||
        !same(left.flowType, right.flowType) ||
        !same(left.dueDate, right.dueDate) ||
        !same(left.currency, right.currency) ||
        !/^[A-Z]{3}$/.test(left.currency)
    )
        return { id, reason: "Instrument, flow, date or currency differs or is missing." };
    const a = read(left),
        b = read(right);
    if (!a || !b) return { id, reason: "Check exact amounts, allocation limits and deduction signs." };
    const gross = b.gross - a.gross,
        withholding = a.tax - b.tax,
        fees = a.fees - b.fees;
    const net = b.net - a.net,
        due = b.due - a.due,
        expected = b.expected - a.expected;
    const gaps = [a.cashGap, b.cashGap, a.dueGap, b.dueGap];
    const offset = net === 0n && !!(gross || withholding || fees);
    return {
        id,
        currency: left.currency,
        gross,
        withholding,
        fees,
        net,
        due,
        expected,
        gaps,
        offset,
        cashResidual: b.cashGap - a.cashGap,
        dueResidual: b.dueGap - a.dueGap
    };
}

export function revisions(from: Snapshot, to: Snapshot) {
    const a = from.inputs,
        b = to.inputs;
    const fields = ["tenantId", "companyId", "bookId", "accountId", "baseCurrency"] as const;
    if (
        !fields.every((k) => same(a.scope?.[k], b.scope?.[k])) ||
        !same(planningId(a), planningId(b)) ||
        !same(from.engineVersion, to.engineVersion) ||
        !from.snapshotId?.trim() ||
        !to.snapshotId?.trim() ||
        from.snapshotId === to.snapshotId ||
        !Number.isFinite(Date.parse(a.recordedAtUtc)) ||
        !Number.isFinite(Date.parse(b.recordedAtUtc))
    )
        return null;
    const left = index(from),
        right = index(to);
    return [...new Set([...left.keys(), ...right.keys()])].map((id) =>
        compare(id, left.get(id), right.get(id))
    );
}
