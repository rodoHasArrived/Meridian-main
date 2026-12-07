import type {
  AnalyticalClassificationAssignment,
  AnalyticalClassificationRevision,
  AnalyticalClassificationScope
} from "@/types/analytical-classifications";

/** Editor text for one classification: one bucket per line, one `SYMBOL = Bucket` per line. */
export interface ClassificationForm {
  name: string;
  description: string;
  scope: AnalyticalClassificationScope;
  bucketsText: string;
  assignmentsText: string;
}

export interface ParsedClassification {
  name: string;
  description: string | null;
  buckets: string[];
  assignments: AnalyticalClassificationAssignment[];
}

export type ClassificationParseResult =
  | { ok: true; value: ParsedClassification }
  | { ok: false; problems: string[] };

export const EMPTY_CLASSIFICATION_FORM: ClassificationForm = {
  name: "",
  description: "",
  scope: "personal",
  bucketsText: "",
  assignmentsText: ""
};

export function formFromRevision(revision: AnalyticalClassificationRevision, scope: AnalyticalClassificationScope): ClassificationForm {
  return {
    name: revision.name,
    description: revision.description ?? "",
    scope,
    bucketsText: revision.buckets.join("\n"),
    assignmentsText: revision.assignments.map(assignment => `${assignment.symbol} = ${assignment.bucket}`).join("\n")
  };
}

function lines(text: string): string[] {
  return text.split(/\r?\n/).map(line => line.trim()).filter(line => line.length > 0);
}

/**
 * Checks what the editor can know locally (shape, bucket references, one bucket per symbol). The
 * server repeats every check and owns the rest, such as names reserved for governed classifications.
 */
export function parseClassificationForm(form: ClassificationForm, unclassifiedBucket = "Unclassified"): ClassificationParseResult {
  const problems: string[] = [];
  const name = form.name.trim();
  if (!name) problems.push("Name the classification.");

  const buckets: string[] = [];
  for (const bucket of lines(form.bucketsText)) {
    if (bucket.toLowerCase() === unclassifiedBucket.toLowerCase())
      problems.push(`"${unclassifiedBucket}" is where unassigned symbols go; it cannot be a bucket.`);
    else if (buckets.some(existing => existing.toLowerCase() === bucket.toLowerCase()))
      problems.push(`Bucket "${bucket}" is listed more than once.`);
    else buckets.push(bucket);
  }
  if (lines(form.bucketsText).length === 0) problems.push("Add at least one bucket.");

  const bySymbol = new Map<string, string>();
  for (const line of lines(form.assignmentsText)) {
    const separator = line.indexOf("=");
    if (separator < 0) {
      problems.push(`Write "${line}" as SYMBOL = Bucket.`);
      continue;
    }
    const symbol = line.slice(0, separator).trim().toUpperCase();
    const bucketText = line.slice(separator + 1).trim();
    const bucket = buckets.find(candidate => candidate.toLowerCase() === bucketText.toLowerCase());
    if (!symbol) {
      problems.push(`"${line}" has no symbol.`);
    } else if (!bucket) {
      problems.push(`${symbol} is assigned to "${bucketText}", which is not one of the buckets.`);
    } else if (bySymbol.has(symbol) && bySymbol.get(symbol) !== bucket) {
      problems.push(`${symbol} is assigned to both "${bySymbol.get(symbol)}" and "${bucket}"; a symbol sits in one bucket.`);
    } else {
      bySymbol.set(symbol, bucket);
    }
  }

  if (problems.length > 0) return { ok: false, problems };
  return {
    ok: true,
    value: {
      name,
      description: form.description.trim() || null,
      buckets,
      assignments: [...bySymbol.entries()]
        .sort(([left], [right]) => (left < right ? -1 : left > right ? 1 : 0))
        .map(([symbol, bucket]) => ({ symbol, bucket }))
    }
  };
}
