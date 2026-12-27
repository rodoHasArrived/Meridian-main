// Runs the vectors the desktop codec and resolver also run (PanelWorkspaceConformanceTests).
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, expect, it } from "vitest";
import { PANEL_WORKSPACE_CATALOG, capabilityUses, findCapability } from "./catalog";
import { LOADABLE_PANEL_TYPES } from "./content";
import { resolvePanelContext } from "./context";
import { decodeWorkspace, encodeWorkspace } from "./document";
import type { ContextDimension, ContextValues, PanelWorkspaceDocument } from "./model";
import { createWorkspace, listTabs } from "./operations";

interface Vectors {
  decode: { name: string; content: string; expected: { status: string; issues: string[]; document: unknown } }[];
  resolve: {
    name: string;
    today: string;
    staleIdentities: string[];
    workspace: { context: ContextValues; unresolved?: ContextDimension[] };
    group: { context: ContextValues; unresolved?: ContextDimension[] };
    panel: { type: string; linked: boolean; overrides: ContextValues; unresolved?: ContextDimension[] };
    expected: { canLoad: boolean; values: ContextValues; dimensions: string[] };
  }[];
}

const vectors = JSON.parse(readFileSync(resolve(process.cwd(), "../../../tests/fixtures/panel-workspaces/conformance.json"), "utf8")) as Vectors;

describe("shared workspace decoding vectors", () => {
  it.each(vectors.decode.map((vector) => [vector.name, vector] as const))("%s", (_name, vector) => {
    const decoded = decodeWorkspace(vector.content);
    expect(decoded.status).toBe(vector.expected.status);
    expect(decoded.issues.map((issue) => `${issue.code} ${issue.path}`.trim())).toEqual(vector.expected.issues);
    expect(decoded.document ? JSON.parse(encodeWorkspace(decoded.document)) : null).toEqual(vector.expected.document);
    if (decoded.document) {
      // What was recovered must itself save and reopen unchanged.
      const again = decodeWorkspace(encodeWorkspace(decoded.document));
      expect(again.document).toEqual(decoded.document);
    }
  });
});

describe("shared context resolution vectors", () => {
  it.each(vectors.resolve.map((vector) => [vector.name, vector] as const))("%s", (_name, vector) => {
    const document: PanelWorkspaceDocument = {
      ...createWorkspace({ workspaceId: "ws", name: "Vector" }),
      ...vector.workspace,
      groups: [{ id: "g", name: "Group", ...vector.group }]
    };
    const { linked, ...panel } = vector.panel;
    const resolved = resolvePanelContext(document, { ...panel, id: "p", groupId: linked ? "g" : null }, {
      today: vector.today, staleIdentities: new Set(vector.staleIdentities)
    });
    expect(resolved.canLoad).toBe(vector.expected.canLoad);
    expect(resolved.values).toEqual(vector.expected.values);
    expect(resolved.dimensions.filter((entry) => entry.state !== "not-set")
      .map((entry) => [entry.dimension, entry.state, entry.source ?? "none", entry.reason].filter(Boolean).join(" "))).toEqual(vector.expected.dimensions);
  });
});

describe("version migration", () => {
  const saved = encodeWorkspace(createWorkspace({ workspaceId: "ws", name: "Old" }));

  it("runs every step in order and reports it", () => {
    const steps: number[] = [];
    const decoded = decodeWorkspace(saved, {
      currentVersion: 3,
      migrations: [2, 1].map((from) => ({ from, migrate: (document) => { steps.push(from); return { ...document, name: `${document.name as string}+${from}` }; } }))
    });
    expect(steps).toEqual([1, 2]);
    expect(decoded.status).toBe("migrated");
    expect(decoded.document?.name).toBe("Old+1+2");
    expect(decoded.document?.schemaVersion).toBe(3);
  });

  it("refuses a version with no step", () => {
    const decoded = decodeWorkspace(saved, { currentVersion: 3, migrations: [] });
    expect(decoded.status).toBe("rejected");
    expect(decoded.issues[0].code).toBe("unsupported-version");
  });
});

describe("panel registry", () => {
  it("offers no way to execute, approve or post", () => {
    for (const panel of PANEL_WORKSPACE_CATALOG.panels) {
      expect(panel.authority).toBe("read-only");
      for (const action of panel.actions) expect(["refresh", "navigate"]).toContain(action.kind);
      expect(panel.readPermissions.length).toBeGreaterThan(0);
    }
  });

  it("has a browser loader for exactly the panels it lists for the browser", () => {
    expect([...LOADABLE_PANEL_TYPES].sort()).toEqual(PANEL_WORKSPACE_CATALOG.panels.filter((panel) => panel.hosts.includes("browser")).map((panel) => panel.id).sort());
  });

  it("accepts a selection only for context the panel uses", () => {
    for (const panel of PANEL_WORKSPACE_CATALOG.panels) {
      for (const dimension of panel.acceptsSelections) expect(capabilityUses(panel, dimension), `${panel.id} ${dimension}`).toBe(true);
    }
  });

  it.each(PANEL_WORKSPACE_CATALOG.templates.map((template) => [template.id, template] as const))("template %s opens cleanly and places every panel once", (_id, template) => {
    const document = createWorkspace({ workspaceId: "ws", name: template.name, template });
    const decoded = decodeWorkspace(encodeWorkspace(document));
    expect(decoded.issues).toEqual([]);
    expect(decoded.document).toEqual(document);
    expect(listTabs(document.layout).flatMap((tabs) => tabs.panelIds).sort()).toEqual(document.panels.map((panel) => panel.id).sort());
    for (const panel of document.panels) expect(findCapability(panel.type)).not.toBeNull();
  });
});
