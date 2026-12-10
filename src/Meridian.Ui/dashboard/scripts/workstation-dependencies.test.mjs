import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { test } from "node:test";
import { dependencyViolations } from "./workstation-dependencies.mjs";
import { RATCHETS, scanRatchets } from "./design-system-ratchets.mjs";
import { currentViolations } from "./workstation-governance.mjs";

function checkout(t, files) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "meridian-dependencies-"));
  t.after(() => fs.rmSync(root, { force: true, recursive: true }));
  for (const [name, text] of Object.entries({
    "tsconfig.json": JSON.stringify({ compilerOptions: { paths: { "@/*": ["./src/*"] } } }),
    "src/screens/.keep": "",
    "src/features/.keep": "",
    ...files
  })) {
    const file = path.join(root, name);
    fs.mkdirSync(path.dirname(file), { recursive: true });
    fs.writeFileSync(file, text);
  }
  return root;
}

test("a feature move retains display checks and cannot add an upward reusable dependency", (t) => {
  const root = checkout(t, {
    "src/features/quality/nested/watch.tsx": 'export const Watch = () => <table><tbody /></table>;',
    "src/design-system/composites/table.ts": 'export { Watch } from "@/features/quality/nested/watch";'
  });
  assert.equal(currentViolations(root)[0].rule, "rawBrowseTable");
  assert.deepEqual([...dependencyViolations(root).keys()],
    ["design-system/composites/table.ts -> features/quality/nested/watch.tsx"]);
});

test("catches relative, dynamic, and types-only edges while allowing components to build down", (t) => {
  const root = checkout(t, {
    "src/features/orders/query.ts": "export type Order = { id: string };",
    "src/features/another/view.ts": 'export type Order = import("../orders/query").Order;',
    "src/design-system/primitives/button.ts": "export const Button = 1;",
    "src/design-system/composites/dialog.ts": 'export { Button } from "../primitives/button";',
    "src/design-system/foundations/index.ts": 'export const open = () => import("../composites/dialog");',
    "src/design-system/patterns/screen.ts": 'export const open = (name: string) => import(name);',
    "src/screens/production.ts": 'export const open = () => import("@meridian/design-system");'
  });
  assert.deepEqual([...dependencyViolations(root).keys()], [
    "design-system/foundations/index.ts -> design-system/composites/dialog.ts",
    "design-system/patterns/screen.ts -> <computed module>",
    "features/another/view.ts -> features/orders/query.ts",
    "screens/production.ts -> @meridian/design-system"
  ]);
});

test("checks composed UI, configured aliases and executable resource directories", (t) => {
  const root = checkout(t, {
    "tsconfig.json": JSON.stringify({ compilerOptions: { paths: { "@app/*": ["./src/features/*"] } } }),
    "src/components/meridian/watch.tsx": "export const Watch = () => <table>{(1).toFixed(2)}</table>;",
    "src/features/quality/query.ts": "export const read = () => 1;",
    "src/styles/helper.ts": 'export { read } from "@app/quality/query";',
    "src/design-system/primitives/label.ts": 'export { read } from "../../styles/helper";',
    "src/design-system/primitives/button.ts": 'export { read } from "@app/quality/query";'
  });
  assert.deepEqual(currentViolations(root).map(item => item.rule), ["rawBrowseTable", "localDisplayFormatter"]);
  assert.equal(scanRatchets(root).rawTables["src/components/meridian/watch.tsx"], 1);
  assert.equal(RATCHETS.handRolledNumberFormatting.count("amount.toFixed(2)"), 1);
  assert.deepEqual([...dependencyViolations(root).keys()], [
    "design-system/primitives/button.ts -> features/quality/query.ts",
    "design-system/primitives/label.ts -> styles/helper.ts"
  ]);
});
