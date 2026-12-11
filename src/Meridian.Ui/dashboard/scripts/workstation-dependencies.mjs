import fs from "node:fs";
import path from "node:path";
import ts from "typescript";
import { sourceFiles } from "./workstation-source-files.mjs";

export const layerEdges = {
  foundations: [],
  primitives: ["foundations"],
  composites: ["foundations", "primitives"],
  financial: ["foundations", "primitives", "composites"],
  analytics: ["foundations", "primitives", "composites", "financial"],
  workstation: ["foundations", "primitives", "composites", "financial", "analytics"],
  patterns: ["foundations", "primitives", "composites", "financial", "analytics", "workstation"],
  adapters: ["foundations", "primitives", "composites", "financial", "analytics", "workstation", "patterns"]
};

function owner(file) {
  const [first, second, third] = file.split("/");
  if (first === "design-system" && Object.hasOwn(layerEdges, second)) return second;
  if (first === "design-system") {
    if (second === "tokens.ts" || second === "fonts.css" || second === "label-case.ts") return "foundations";
    if (second === "primitives.tsx") return "adapters"; // Compatibility barrel.
    if (["masthead.tsx", "nav-rail.tsx", "trust-strip.tsx"].includes(second)) return "workstation";
    if (second === "assets.ts") return "adapters";
    return "primitives";
  }
  if (first === "components" && second === "ui") return "composites";
  if (first === "components" && second === "charts") return "analytics";
  if (first === "screens") return "screen";
  if (first === "features") return `feature:${second}`;
  if ((first === "assets" || first === "styles") && !/\.[cm]?[jt]sx?$/.test(file)) return "resources";
  if (first === "lib" && ["utils.ts", "time.ts", "local-date.ts", "format.ts", "exact-decimal.ts",
    "bond-decimal-format.ts", "display-labels.ts"].includes(second)) return "presentation support";
  if (first === "components" && second === "meridian" &&
    ["ui-kit-primitives.tsx", "dense-row-detail-accessibility.tsx", "detail-pane.tsx", "detail-pane.view-model.ts"].includes(third)) return "composites";
  return "application";
}

export function moduleReferences(source) {
  const references = [];
  const add = node => references.push({ node, specifier: ts.isStringLiteralLike(node) ? node.text : null });
  function visit(node) {
    if ((ts.isImportDeclaration(node) || ts.isExportDeclaration(node)) && node.moduleSpecifier) add(node.moduleSpecifier);
    if (ts.isExternalModuleReference(node) && node.expression) add(node.expression);
    if (ts.isImportTypeNode(node) && ts.isLiteralTypeNode(node.argument)) add(node.argument.literal);
    if (ts.isNewExpression(node) && node.expression.getText(source) === "URL" &&
        node.arguments?.length === 2 && node.arguments[1].getText(source) === "import.meta.url") {
      add(node.arguments[0]);
    }
    if (ts.isCallExpression(node) && (node.expression.kind === ts.SyntaxKind.ImportKeyword ||
      (ts.isIdentifier(node.expression) && node.expression.text === "require") ||
      (ts.isPropertyAccessExpression(node.expression) && node.expression.expression.getText(source) === "import.meta" &&
        node.expression.name.text === "glob"))) {
      if (node.arguments.length) add(node.arguments[0]);
    }
    ts.forEachChild(node, visit);
  }
  visit(source);
  return references;
}

function forbidden(from, to) {
  if (to === "portable package" || to === "outside dashboard") return true;
  if (Object.hasOwn(layerEdges, from)) {
    return to !== from && to !== "resources" && to !== "presentation support" && !layerEdges[from].includes(to);
  }
  if (from === "presentation support") return !["presentation support", "resources", "foundations"].includes(to);
  return from.startsWith("feature:") && (to === "screen" || (to.startsWith("feature:") && from !== to));
}

export function dependencyViolations(dashboard) {
  const sourceRoot = path.join(dashboard, "src");
  const configPath = path.join(dashboard, "tsconfig.json");
  const config = ts.readConfigFile(configPath, ts.sys.readFile);
  const { options } = ts.parseJsonConfigFileContent(config.config, ts.sys, dashboard);
  const cache = ts.createModuleResolutionCache(dashboard, file => file, options);
  const result = new Map();
  for (const file of sourceFiles(sourceRoot)) {
    const from = path.relative(sourceRoot, file).split(path.sep).join("/");
    const fromOwner = owner(from);
    const source = ts.createSourceFile(file, fs.readFileSync(file, "utf8"), ts.ScriptTarget.Latest, true);
    for (const { node, specifier } of moduleReferences(source)) {
      let to;
      let toOwner;
      if (specifier === null) {
        if (!Object.hasOwn(layerEdges, fromOwner) && fromOwner !== "presentation support") continue;
        to = "<computed module>";
        toOwner = "outside dashboard";
      } else if (specifier.replaceAll("%20", " ").includes("Meridian Design System") ||
          /^(?:@meridian\/design-system)(?:\/|$)/.test(specifier)) {
        to = specifier;
        toOwner = "portable package";
      } else {
        const reference = specifier.split(/[?#]/, 1)[0];
        const resolution = ts.resolveModuleName(reference, file, options, ts.sys, cache).resolvedModule;
        if (resolution?.isExternalLibraryImport) continue;
        let resolved = resolution?.resolvedFileName;
        if (!resolved && reference.startsWith("@/")) resolved = path.join(sourceRoot, reference.slice(2));
        if (!resolved && reference.startsWith("/")) resolved = path.join(dashboard, reference.slice(1));
        if (!resolved && reference.startsWith(".")) resolved = path.resolve(path.dirname(file), reference);
        if (!resolved) continue; // An unresolved bare package name is handled by the compiler or bundler.
        to = path.relative(sourceRoot, resolved).split(path.sep).join("/");
        toOwner = to.startsWith("../") ? "outside dashboard" : owner(to);
      }
      if (!forbidden(fromOwner, toOwner)) continue;
      const id = `${from} -> ${to}`;
      const line = source.getLineAndCharacterOfPosition(node.getStart(source)).line + 1;
      result.set(id, `src/${from}:${line} (${fromOwner}) may not depend on ${to} (${toOwner}).`);
    }
  }
  return result;
}

export function checkDependencies(dashboard) {
  const baseline = JSON.parse(fs.readFileSync(path.join(dashboard, "scripts/workstation-dependencies.baseline.json"), "utf8"));
  const current = dependencyViolations(dashboard);
  return [
    ...[...current].filter(([id]) => !Object.hasOwn(baseline, id)).map(([, issue]) => issue),
    ...Object.keys(baseline).filter(id => !current.has(id)).map(id => `Remove resolved dependency exception: ${id}`),
    ...Object.entries(baseline).filter(([, reason]) => typeof reason !== "string" || !reason.trim())
      .map(([id]) => `Document dependency exception: ${id}`)
  ];
}
