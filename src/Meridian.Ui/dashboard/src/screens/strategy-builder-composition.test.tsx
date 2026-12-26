import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { useMemo, useState } from "react";
import { fireEvent, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { describe, expect, it } from "vitest";
import type { StrategyDefinition, StrategyDefinitionDiagnostic } from "@/types";
import { StrategyBuilderEditor } from "./strategy-builder-editor";
import { BuilderEditorProvider } from "./strategy-builder-fields";
import { describeSelection } from "./strategy-builder-composition.reader";
import { appendOptionalItem, createScaleIn, parseArgumentNames, removeOptionalItem } from "./strategy-builder-composition.view-model";
import {
  buildDecisionRows,
  countDiagnosticsBySection,
  createBlankDefinition,
  createRule,
  declaredAliases,
  definitionFingerprint,
  groupDiagnostics,
  normalizeDefinition,
  setDefinitionValue
} from "./strategy-builder-screen.view-model";

/** The engine's own serialization of a definition that uses every composition part; a .NET test keeps it current. */
const ENGINE_JSON = JSON.parse(readFileSync(
  resolve(process.cwd(), "../../../tests/Meridian.Backtesting.Tests/Fixtures/composed-strategy.definition.json"), "utf8")) as StrategyDefinition;

function parsed(value: unknown): StrategyDefinition {
  const result = normalizeDefinition(value);
  if (!result.ok) throw new Error(JSON.stringify(result));
  expect(result.ignored).toEqual([]);
  return result.definition;
}

function Harness({ initial, findings = [], onChange }: {
  initial: StrategyDefinition; findings?: StrategyDefinitionDiagnostic[]; onChange?: (definition: StrategyDefinition) => void;
}) {
  const [definition, setDefinition] = useState(initial);
  const diagnostics = useMemo(() => groupDiagnostics(definition, findings), [definition, findings]);
  const change = (update: (current: StrategyDefinition) => StrategyDefinition) => setDefinition((current) => {
    const next = update(current);
    onChange?.(next);
    return next;
  });
  return (
    <BuilderEditorProvider value={{
      definition, diagnostics, aliases: declaredAliases(definition), instrumentCards: [], securityMasterUnavailable: false,
      setField: (path, value) => change((current) => setDefinitionValue(current, path, value)),
      editStructure: change, noteExpressionFocus: () => undefined, insertExpressionText: () => undefined
    }}>
      <StrategyBuilderEditor counts={countDiagnosticsBySection(diagnostics)} symbolSearch={false} />
    </BuilderEditorProvider>
  );
}

describe("strategy composition", () => {
  it("reads what the engine writes without losing or adding anything", () => {
    expect(parsed(ENGINE_JSON)).toEqual(ENGINE_JSON);
  });

  it("leaves a definition that uses no composition exactly as it was", () => {
    const blank = createBlankDefinition();

    expect(definitionFingerprint(parsed(blank))).toBe(definitionFingerprint(blank));
    const added = appendOptionalItem({ ...blank, rules: [createRule()] }, "rules[0].scaleIns", createScaleIn());
    expect(added.rules[0].scaleIns).toHaveLength(1);
    expect(definitionFingerprint(removeOptionalItem(added, "rules[0].scaleIns", 0))).toBe(definitionFingerprint({ ...blank, rules: [createRule()] }));
  });

  it("puts findings beside the composition fields they are about", () => {
    const { byPath, unmapped } = groupDiagnostics(ENGINE_JSON, [
      "groups[0].members[1].instrument", "components[0].parameters", "selections[0].weightBy", "series[1].forEach",
      "rules[0].scaleIns[1].when", "parameterSpecifications.held", "parameterConstraints[0].require"
    ].map((path) => ({ severity: "Error", path, message: path })));

    expect(unmapped).toEqual([]);
    for (const [path, findings] of Object.entries(byPath)) expect(findings.map((finding) => finding.message)).toEqual([path]);
    expect(countDiagnosticsBySection({ byPath, unmapped })).toMatchObject({ groups: { errors: 1 }, selections: { errors: 1 }, parameters: { errors: 2 } });
  });

  it("describes a selection decision in one line", () => {
    const members = [
      { instrument: "S1", status: "Added" as const, side: "Buy" as const, rank: 1, score: 2.5, weight: 0.4 },
      { instrument: "S3", status: "Added" as const, side: "Sell" as const, rank: 4, score: -1, weight: -0.2 },
      { instrument: "S2", status: "Dropped" as const, side: "Buy" as const, rank: 3, score: 0.1, weight: 0 },
      { instrument: "S4", status: "LeftUnranked" as const, side: "Buy" as const, rank: null, score: null, weight: null }
    ];

    expect(describeSelection(members)).toMatch(/^S1 added, rank 1, 40.*; S3 added, short, rank 4, .*20.*; S2 dropped, rank 3; S4 left as is, no data$/);
    const [row] = buildDecisionRows([{ date: "2024-02-01", series: {}, events: [{ rule: "pick", action: "Select", reason: null, notional: 10, members }] }]);
    expect(row).toMatchObject({ action: "Select", selection: describeSelection(members) });
  });

  it("reads argument names as they are typed", () => {
    expect(parseArgumentNames("")).toEqual([]);
    expect(parseArgumentNames("instrument, days")).toEqual(["instrument", "days"]);
    expect(parseArgumentNames("instrument, ")).toEqual(["instrument", ""]);
  });

  it("builds a ranked selection from the form that equals one written as data", async () => {
    const user = userEvent.setup();
    let latest = createBlankDefinition();
    render(<Harness onChange={(definition) => { latest = definition; }} initial={{
      ...latest, instruments: [{ alias: "A", symbol: "AAA", constants: {} }, { alias: "B", symbol: "BBB", constants: {} }],
      parameters: { days: 60 }, series: [{ name: "momentum", expression: "pct_change(member.close, days)" }]
    }} />);
    const type = (label: string, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } });

    await user.click(screen.getByRole("button", { name: "Add group" }));
    type("Group 1 name", "pool");
    await user.click(screen.getByRole("button", { name: "Add every other instrument" }));
    type("Group 1 member 2 from", "2020-01-31");
    await user.selectOptions(screen.getByLabelText("Series 1 calculate for"), "pool");
    await user.click(screen.getByRole("button", { name: "Add selection" }));
    type("Selection 1 name", "best");
    type("Selection 1 when", "new_month");
    type("Selection 1 score", "member.momentum");
    await user.click(screen.getByRole("button", { name: "Set limits for days" }));
    type("Limits of days smallest", "20");
    type("Limits of days largest", "abc");

    expect(parsed(latest)).toEqual({
      ...createBlankDefinition(),
      instruments: latest.instruments,
      parameters: { days: 60 },
      series: [{ name: "momentum", expression: "pct_change(member.close, days)", forEach: "pool" }],
      groups: [{ name: "pool", members: [{ instrument: "A" }, { instrument: "B", from: "2020-01-31" }] }],
      selections: [{
        name: "best", group: "pool", when: "new_month", everyDays: 0, score: "member.momentum", prefer: "Highest", count: "1", exposure: "1",
        unfilled: "Redistribute", minimumMembers: 1, tolerance: 0.01, order: { type: "Market", limitOffsetBps: 0 }
      }],
      parameterSpecifications: { days: { min: 20 } }
    });
    expect(screen.getByText("Enter a number, or leave it blank.")).toBeInTheDocument();
  });

  it("edits stages, components and constraints, shows findings, and is accessible", async () => {
    const user = userEvent.setup();
    let latest = ENGINE_JSON;
    const { container } = render(<Harness initial={ENGINE_JSON} onChange={(definition) => { latest = definition; }}
      findings={[{ severity: "Error", path: "selections[0].score", message: "Unknown field." }]} />);

    expect(within(screen.getByRole("region", { name: "Selections" })).getByText("Unknown field.")).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Add partial close" }));
    fireEvent.change(screen.getByLabelText("Component 1 arguments"), { target: { value: "x, n" } });
    await user.click(screen.getByRole("button", { name: "Remove constraint 1" }));

    expect(latest.rules[0].scaleOuts?.at(-1)).toEqual({ reason: "", when: "", fraction: "0.5" });
    expect(latest.components?.[0].parameters).toEqual(["x", "n"]);
    expect(latest.parameterConstraints).toHaveLength((ENGINE_JSON.parameterConstraints?.length ?? 0) - 1);
    expect((await axe(container)).violations.map((violation) => violation.id)).toEqual([]);
  });
});
