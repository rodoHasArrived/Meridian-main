import fs from "node:fs";
import path from "node:path";

export function sourceFiles(directory) {
  return fs.readdirSync(directory, { withFileTypes: true }).flatMap(entry => {
    const file = path.join(directory, entry.name);
    if (entry.isDirectory()) return sourceFiles(file);
    return /\.[cm]?[jt]sx?$/.test(entry.name) && !/\.(?:test|spec|d)\.[cm]?[jt]sx?$/.test(entry.name) ? [file] : [];
  }).sort();
}

export function presentationFiles(dashboard) {
  const root = path.join(dashboard, "src");
  return sourceFiles(root).filter(file => {
    const [owner] = path.relative(root, file).split(path.sep);
    if (["dev", "test", "scenarios"].includes(owner) || /\.scenario\.[jt]sx?$/.test(file)) return false;
    return /\.[jt]sx$/.test(file) || ["screens", "features", "components", "design-system"].includes(owner);
  });
}
