export type CsvCell = string | number | boolean | null | undefined;

export function serializeCsv(headers: string[], rows: CsvCell[][]): string {
  return [
    headers.map(escapeCsvCell).join(","),
    ...rows.map((row) => row.map(escapeCsvCell).join(",")),
  ].join("\n");
}

export function downloadCsv(filename: string, csv: string): boolean {
  return downloadText(filename, csv, "text/csv;charset=utf-8");
}

export function downloadText(filename: string, text: string, type = "text/plain;charset=utf-8"): boolean {
  if (typeof document === "undefined" || typeof URL === "undefined") {
    return false;
  }

  const blob = new Blob([text], { type });
  const url = URL.createObjectURL(blob);
  const anchor = document.createElement("a");
  anchor.href = url;
  anchor.download = filename;
  anchor.click();
  setTimeout(() => URL.revokeObjectURL(url), 0);
  return true;
}

export async function copyTextToClipboard(text: string): Promise<boolean> {
  if (typeof navigator === "undefined" || !navigator.clipboard?.writeText) {
    return false;
  }

  try {
    await navigator.clipboard.writeText(text);
    return true;
  } catch {
    return false;
  }
}

/** Neutralize spreadsheet formulas before CSV quoting. Numeric source cells bypass this step. */
export function neutralizeCsvText(text: string): string {
  return /^[\s]*[=+\-@\t\r]/.test(text) ? "'" + text : text;
}

export function escapeCsvCell(value: CsvCell): string {
  if (value === null || value === undefined) {
    return "";
  }

  const cell = String(value);
  const escaped = cell.replace(/"/g, '""');
  return /[",\r\n]/.test(cell) ? `"${escaped}"` : escaped;
}
