// @vitest-environment node
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { afterEach, describe, expect, it, vi } from "vitest";
import { compareWithBaseline, initializeVisualBaseline, isAdHocBadgeClass, RATCHETS, readBaseline, scanRatchets, writeReducedBaseline, type RatchetCounts } from "../../scripts/design-system-ratchets.mjs";

const temporaryDirectories: string[] = [];
afterEach(() => {
  vi.restoreAllMocks();
  for (const directory of temporaryDirectories.splice(0)) fs.rmSync(directory, { recursive: true, force: true });
});

function counts(files: Record<string, number> = {}): RatchetCounts {
  return Object.fromEntries(Object.keys(RATCHETS).map((name) => [name, name === "rawTables" ? files : {}]));
}

function baselineFixture(value: unknown = counts()) {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), "meridian-ratchet-"));
  temporaryDirectories.push(directory);
  const file = path.join(directory, "baseline.json");
  fs.writeFileSync(file, JSON.stringify(value));
  return { file, directory, original: fs.readFileSync(file) };
}

describe("design-system ratchets", () => {
  it("counts placeholder literals but not server-status comparisons, case labels or marked enum values", () => {
    const count = RATCHETS.placeholderVocabulary.count;
    expect(count('const label = value ?? "—";')).toBe(1);
    expect(count('return { amount: "Unavailable", unit: null };')).toBe(1);
    expect(count('detail: owner || "Not recorded"')).toBe(1);
    expect(count('if (status === "Unavailable") return;')).toBe(0);
    expect(count('switch (state) { case "Unavailable": break; }')).toBe(0);
    expect(count('status: "Unavailable", // placeholder-vocabulary-ignore: server enum')).toBe(0);
    expect(count('// placeholder-vocabulary-ignore: server enum\nstatus: "Unavailable",')).toBe(0);
    expect(count('const label = value ?? VALUE_STATE_LABELS.unavailable;')).toBe(0);
    expect(count('<span className="text-xs">—</span>')).toBe(1);
    expect(count('<span>{VALUE_STATE_LABELS.unavailable}</span>')).toBe(0);
  });

  it("counts a rationale sent as a fixed string, but not typed text or an empty form field", () => {
    const count = RATCHETS.literalDecisionRationale.count;
    expect(count('return { rationale: "Approved from browser Reporting workspace." };')).toBe(1);
    expect(count("return { rationale: `Approved ${name}` };")).toBe(1);
    expect(count("return { rationale: typed.trim() };")).toBe(0);
    expect(count('setDecision({ template, rationale: "" });')).toBe(0);
    expect(count("interface Request { rationale: string }")).toBe(0);
  });

  it("counts hand-styled native selects", () => {
    expect(RATCHETS.rawSelects.count("<Select id=\"a\"><option /></Select>")).toBe(0);
    expect(RATCHETS.rawSelects.count("<select\n  id=\"a\">")).toBe(1);
  });

  it.each([
    ["rawScreenInputs", "input", "Input"],
    ["rawScreenTextareas", "textarea", "TextArea"],
    ["rawScreenButtons", "button", "Button"],
    ["rawScreenTables", "table", "DenseDataTable"]
  ] as const)("counts native %s occurrences, including multiple tags on a line", (name, tag, adapter) => {
    expect(RATCHETS[name].count(`<${tag} /><${tag}\n id="a" />`)).toBe(2);
    expect(RATCHETS[name].count(`<${adapter} />`)).toBe(0);
  });

  it("counts explicit screen colors, arbitrary radii, and direct font-family declarations", () => {
    expect(RATCHETS.hardCodedColorLiterals.count('color: "#123456"; background: rgb(2, 4, 6);')).toBe(2);
    expect(RATCHETS.hardCodedColorLiterals.count('color: "var(--chart-equity)"; color: hsl(var(--chart-axis));')).toBe(0);
    expect(RATCHETS.hardCodedRadii.count('className="rounded-[2px]"; border-radius: var(--radius-card);')).toBe(1);
    expect(RATCHETS.hardCodedRadii.count("border-radius: 2px 0 0 2px;")).toBe(1);
    expect(RATCHETS.directFontFamilies.count('font-family: "Segoe UI", sans-serif;')).toBe(1);
    expect(RATCHETS.directFontFamilies.count('font-family: var(--font-body), sans-serif;')).toBe(0);
  });

  it("finds non-role focus/selection colors and local tabs and table grids", () => {
    expect(RATCHETS.nonRoleFocusStyles.count('className="focus-visible:ring-2 focus-visible:ring-primary focus-visible:ring-[var(--interaction-focus)]"')).toBe(1);
    expect(RATCHETS.nonRoleSelectionStyles.count('className="aria-selected:bg-primary aria-pressed:bg-[var(--interaction-selected)]"')).toBe(1);
    expect(RATCHETS.localTabRoles.count('<div role="tablist"><button role="tab">A</button></div>')).toBe(2);
    expect(RATCHETS.localTableRoles.count('<div role="grid" /><section role="table" />')).toBe(2);
  });

  it("limits the screen control ratchets to production screen files", () => {
    const directory = fs.mkdtempSync(path.join(os.tmpdir(), "meridian-screen-ratchet-"));
    temporaryDirectories.push(directory);
    for (const owner of ["screens", "components", "styles"]) fs.mkdirSync(path.join(directory, "src", owner), { recursive: true });
    fs.writeFileSync(path.join(directory, "src/screens/screen.tsx"), "<input /><button />");
    fs.writeFileSync(path.join(directory, "src/screens/screen.test.tsx"), "<input />");
    fs.writeFileSync(path.join(directory, "src/components/adapter.tsx"), "<input />");
    fs.writeFileSync(path.join(directory, "src/styles/screen.css"), "font-family: 'Segoe UI';");
    const scan = scanRatchets(directory);
    expect(scan.rawScreenInputs).toEqual({ "src/screens/screen.tsx": 1 });
    expect(scan.rawScreenButtons).toEqual({ "src/screens/screen.tsx": 1 });
    expect(scan.directFontFamilies).toEqual({ "src/styles/screen.css": 1 });
  });

  it("accepts stylesheet paths only for visual ratchets", () => {
    const visualBaseline = counts();
    visualBaseline.hardCodedColorLiterals = { "src/styles/screen.css": 1 };
    const baseline = baselineFixture(visualBaseline);
    expect(readBaseline(baseline.file).hardCodedColorLiterals).toEqual({ "src/styles/screen.css": 1 });

    const controlBaseline = counts();
    controlBaseline.rawTables = { "src/styles/screen.css": 1 };
    const invalid = baselineFixture(controlBaseline);
    expect(() => readBaseline(invalid.file)).toThrow("unsafe or non-presentation source path");
  });

  it.each(["rawScreenInputs", "rawScreenTextareas", "rawScreenButtons", "rawScreenTables"] as const)(
    "rejects new %s occurrences even if another file improves", (name) => {
      const baseline = counts();
      baseline[name] = { "src/screens/old.tsx": 2 };
      const current = counts();
      current[name] = { "src/screens/new.tsx": 1 };
      expect(compareWithBaseline(current, baseline).regressions).toHaveLength(1);
    }
  );

  it("keeps hand-styled native selects out of every component, not only screens", () => {
    const srcRoot = path.resolve(__dirname, "..");
    const offenders: string[] = [];
    const walk = (dir: string) => {
      for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
        const full = path.join(dir, entry.name);
        if (entry.isDirectory()) walk(full);
        else if (/\.tsx$/.test(entry.name) && !/\.test\.tsx$/.test(entry.name)
          && path.relative(srcRoot, full).split(path.sep).join("/") !== "components/ui/select.tsx"
          && /<select\b/.test(fs.readFileSync(full, "utf8"))) offenders.push(path.relative(srcRoot, full));
      }
    };
    walk(srcRoot);
    expect(offenders).toEqual([]);
  });

  // Phase 2 turned these rules on with a baseline of existing offenders: no file may gain an
  // occurrence, no new file may introduce one, and progress must be locked in by lowering the
  // baseline (`npm run ratchets:update`).
  it("lets no screen add hand-styled status chips, direct Intl or hand-rolled number formatting, local money formatters, raw tables, PascalCase enum text or raw ISO timestamps", () => {
    const { regressions, improvements } = compareWithBaseline();

    expect(regressions, "Use StatusBadge (@/design-system/status), @/lib/format, @/lib/display-labels and DenseDataTable instead.").toEqual([]);
    expect(improvements, "Lower the baseline with `npm run ratchets:update`.").toEqual([]);
    // Reads every source file, so it needs more than the suite's default limit on a slow machine.
  }, 60_000);

  it("recognizes a hand-styled status chip but not ordinary uppercase text", () => {
    expect(isAdHocBadgeClass("rounded-sm border px-2 py-1 font-mono text-[10px] uppercase tracking-[0.14em]")).toBe(true);
    expect(isAdHocBadgeClass("text-[10px] uppercase tracking-[0.14em] text-muted-foreground")).toBe(false);
    expect(isAdHocBadgeClass("rounded-sm border px-2 py-1 text-sm")).toBe(false);
  });

  it("counts direct Intl formatting calls", () => {
    const source = "new Intl.NumberFormat('en-US').format(1); value.toLocaleString(); d.toLocaleDateString();";
    expect(RATCHETS.directIntlFormatting.count(source)).toBe(3);
    expect(RATCHETS.directIntlFormatting.count("const options: Intl.DateTimeFormatOptions = { timeZone: \"UTC\" };")).toBe(0);
  });

  it("counts hand-rolled toFixed formatting", () => {
    expect(RATCHETS.handRolledNumberFormatting.count("`${(share * 100).toFixed(1)}%` + value.toFixed(2)")).toBe(2);
    expect(RATCHETS.handRolledNumberFormatting.count("formatPercent(share * 100, { maximumFractionDigits: 1 })")).toBe(0);
  });

  it("counts money and P&L formatters defined in a screen but not shared imports or other helpers", () => {
    const source = [
      "function formatPnl(value: number) {}",
      "export function formatSignedCurrency(value: number) {}",
      "const fmtMoney = (value: number) => value;",
      "import { formatMoney, formatPnl } from \"@/lib/format\";",
      "function formatDateTime(value: string) {}",
      "function formatCountLabel(count: number) {}"
    ].join("\n");
    expect(RATCHETS.localMoneyFormatters.count(source)).toBe(3);
  });

  it("counts PascalCase enum identifiers in rendered text but not product names, code or sentence-case labels", () => {
    const count = RATCHETS.pascalCaseRenderedText.count;
    expect(count("<p>PartialFill · PartiallyFilled</p>")).toBe(2);
    expect(count('{ id: "status", label: "ControlEvaluated" }')).toBe(1);
    expect(count('<Badge title="ReviewRequired">Review</Badge>')).toBe(1);
    expect(count("<p>Partial fill · Partly filled</p>")).toBe(0);
    expect(count("<p>Open the PlotTool workstation</p>")).toBe(0);
    expect(count('if (status === "PartiallyFilled") return formatEnumLabel(status);')).toBe(0);
    expect(count("const rows = useMemo<AuditTrailRow[]>(() => build(entries), [entries]);")).toBe(0);
  });

  it("counts raw ISO timestamps rendered into JSX but not formatted ones, props or exports", () => {
    const count = RATCHETS.isoTimestampsInJsx.count;
    expect(count("<time>{entry.occurredAt}</time>")).toBe(1);
    expect(count('{ id: "at", label: "Recorded", render: (entry) => entry.recordedAtUtc },')).toBe(1);
    expect(count("<p>Read {new Date().toISOString()}</p>")).toBe(1);
    expect(count("<p>Cut-off 2026-05-29T11:00:00Z</p>")).toBe(1);
    expect(count("<TimeText value={entry.occurredAt} />")).toBe(0);
    expect(count("<p>{formatTimestamp(entry.occurredAt)}</p>")).toBe(0);
    expect(count('{ id: "at", exportValue: (entry) => entry.occurredAt },')).toBe(0);
    expect(count("const key = `${entry.occurredAt}`;")).toBe(0);
  });

  it("counts raw tables but not table-system tables", () => {
    const source = '<table className="w-full text-sm"><table className="dense-data-table" aria-label="Ledger"><table>';
    expect(RATCHETS.rawTables.count(source)).toBe(2);
  });

  it("records only reductions, sorting retained paths and preserving every category", () => {
    const baseline = baselineFixture(counts({ "src/screens/z.tsx": 4, "src/screens/a.tsx": 2, "src/screens/removed.tsx": 1 }));
    expect(writeReducedBaseline(counts({ "src/screens/z.tsx": 3, "src/screens/a.tsx": 2 }), baseline.file)).toBe(true);
    const saved = readBaseline(baseline.file);
    expect(Object.keys(saved)).toEqual(Object.keys(RATCHETS));
    expect(Object.keys(saved.rawTables)).toEqual(["src/screens/a.tsx", "src/screens/z.tsx"]);
    expect(saved.rawTables["src/screens/z.tsx"]).toBe(3);
    expect(saved.rawTables["src/screens/removed.tsx"]).toBeUndefined();
    expect(fs.readdirSync(baseline.directory)).toEqual(["baseline.json"]);
  });

  it("seeds new visual categories once and refuses to replace an established baseline", () => {
    const baseline = baselineFixture();
    const current = counts();
    current.hardCodedColorLiterals = { "src/screens/screen.tsx": 2 };

    initializeVisualBaseline(current, baseline.file);

    expect(readBaseline(baseline.file).hardCodedColorLiterals).toEqual({ "src/screens/screen.tsx": 2 });
    expect(compareWithBaseline(current, readBaseline(baseline.file))).toEqual({ regressions: [], improvements: [] });
    const seeded = fs.readFileSync(baseline.file);
    expect(() => initializeVisualBaseline(current, baseline.file)).toThrow("visual baseline is already seeded");
    expect(fs.readFileSync(baseline.file)).toEqual(seeded);
  });

  it("leaves an unchanged baseline byte-for-byte intact", () => {
    const current = counts({ "src/screens/a.tsx": 2 });
    const baseline = baselineFixture(current);
    expect(writeReducedBaseline(current, baseline.file)).toBe(false);
    expect(fs.readFileSync(baseline.file)).toEqual(baseline.original);
  });

  it.each([
    counts({ "src/screens/a.tsx": 3 }),
    counts({ "src/screens/new.tsx": 1 })
  ])("rejects per-file growth even when total occurrences decrease", (current) => {
    const baseline = baselineFixture(counts({ "src/screens/a.tsx": 2, "src/screens/removed.tsx": 10 }));
    expect(() => writeReducedBaseline(current, baseline.file)).toThrow("Refusing to increase");
    expect(fs.readFileSync(baseline.file)).toEqual(baseline.original);
    expect(fs.readdirSync(baseline.directory)).toEqual(["baseline.json"]);
  });

  it.each([
    {}, { ...counts(), unknown: {} }, { ...counts(), rawTables: [] },
    counts({ "src/screens/a.tsx": -1 }), counts({ "src/screens/a.tsx": 0 }), counts({ "src/screens/a.tsx": 1.5 }),
    counts({ "src/screens/../a.tsx": 1 }), counts({ "src/screens/a.test.tsx": 1 }), counts({ "src\\screens\\a.tsx": 1 })
  ])("rejects malformed baseline structure without overwriting it", (value) => {
    const baseline = baselineFixture(value);
    expect(() => writeReducedBaseline(counts(), baseline.file)).toThrow("Cannot use ratchet baseline");
    expect(fs.readFileSync(baseline.file)).toEqual(baseline.original);
  });

  it("fails closed for missing baselines and invalid JSON", () => {
    const baseline = baselineFixture();
    fs.writeFileSync(baseline.file, "{");
    expect(() => writeReducedBaseline(counts(), baseline.file)).toThrow("Cannot use ratchet baseline");
    expect(fs.readFileSync(baseline.file, "utf8")).toBe("{");
    fs.unlinkSync(baseline.file);
    expect(() => writeReducedBaseline(counts(), baseline.file)).toThrow("Cannot use ratchet baseline");
    expect(fs.existsSync(baseline.file)).toBe(false);
  });

  it("retains the original and removes temporary files when atomic replacement fails", () => {
    const baseline = baselineFixture(counts({ "src/screens/a.tsx": 2 }));
    vi.spyOn(fs, "renameSync").mockImplementation(() => { throw new Error("Replacement unavailable"); });
    expect(() => writeReducedBaseline(counts(), baseline.file)).toThrow("Replacement unavailable");
    expect(fs.readFileSync(baseline.file)).toEqual(baseline.original);
    expect(fs.readdirSync(baseline.directory)).toEqual(["baseline.json"]);
  });
});
