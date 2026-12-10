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
  return ["screens", "features"].flatMap(owner => sourceFiles(path.join(dashboard, "src", owner)));
}
