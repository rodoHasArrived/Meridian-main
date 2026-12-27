// @vitest-environment node

import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import postcss, { type Rule } from "postcss";
import { describe, expect, it } from "vitest";

const read = (file: string) => postcss.parse(readFileSync(resolve(process.cwd(), "src/styles", file), "utf8"));
const shell = read("app-shell.css");
const nav = read("workspace-nav.css");

function rule(root: postcss.Root, selector: string, inMedia?: string): Map<string, string> {
  const result = new Map<string, string>();
  root.walkRules((node: Rule) => {
    if (node.selector !== selector) return;
    const media = node.parent?.type === "atrule" ? (node.parent as postcss.AtRule).params : undefined;
    if (media !== inMedia) return;
    node.walkDecls((decl) => { result.set(decl.prop, decl.value); });
  });
  return result;
}

describe("semantic shell dimensions", () => {
  it("declares one :root source for shell chrome dimensions", () => {
    const tokens = rule(shell, ":root");
    expect(Object.fromEntries(tokens)).toMatchObject({
      "--shell-masthead-height": "3rem",
      "--shell-title-min-height": "2.5rem",
      "--shell-scope-min-height": "2.5rem",
      "--shell-rail-width": "14rem",
      "--shell-content-inset": "0.75rem",
      "--shell-action-gap": "0.5rem"
    });
  });

  it("uses the tokens for the masthead, rail, header row and workbench inset", () => {
    expect(rule(shell, ".workstation-masthead").get("min-height")).toBe("var(--shell-masthead-height)");
    expect(rule(shell, ".workstation-shell").get("grid-template-columns")).toBe("var(--shell-rail-width) minmax(0, 1fr)");
    expect(rule(nav, ".operator-rail").get("width")).toBe("var(--shell-rail-width)");
    expect(rule(shell, ".workstation-actions").get("gap")).toBe("var(--shell-action-gap)");

    const header = rule(shell, ".workspace-header-shell.workstation-header-row");
    expect(header.get("min-height")).toBe("var(--shell-title-min-height)");
    expect(header.get("padding")).toBe("0.25rem var(--shell-gutter-inline)");

    // The workbench body shares the header's inline gutter and uses the compact top inset.
    expect(rule(shell, ".workbench-scroll").get("padding")).toBe("var(--shell-content-inset) var(--shell-gutter-inline) 1.25rem");
    expect(rule(shell, ".workspace-header-shell.workstation-header-row", "(max-width: 980px)").get("padding")).toBe("0.375rem var(--shell-content-inset)");

    // The live-environment banner follows the same gutters as the header row at both widths.
    expect(rule(shell, ".workstation-live-banner").get("padding-inline")).toBe("var(--shell-gutter-inline)");
    expect(rule(shell, ".workstation-live-banner", "(max-width: 980px)").get("padding-inline")).toBe("var(--shell-content-inset)");
  });

  it("uses floors, never caps, so shell rows grow instead of clipping warnings", () => {
    for (const selector of [".workstation-masthead", ".workspace-header-shell.workstation-header-row", ".workbench-scroll"]) {
      const declarations = rule(shell, selector);
      expect(declarations.has("max-height"), selector).toBe(false);
      expect(declarations.has("height") && declarations.get("height") !== "100%", selector).toBe(false);
    }
    expect(rule(shell, ".workstation-header-scope", "(max-width: 980px)").get("min-height")).toBe("var(--shell-scope-min-height)");
  });

  it("keeps scroll containment on the workbench body", () => {
    const scroll = rule(shell, ".workbench-scroll");
    expect(scroll.get("overflow")).toBe("auto");
    expect(scroll.get("min-height")).toBe("0");
  });
});
