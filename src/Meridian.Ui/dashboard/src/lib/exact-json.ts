import { equalExactDecimals } from "@/lib/exact-financial-value";

/** A JSON number kept as text, for a value JavaScript's own number would round. */
export class ExactJsonNumber {
  constructor(readonly text: string) {
    if (!/^-?(?:0|[1-9]\d*)(?:\.\d+)?$/.test(text)) throw new RangeError(`"${text}" is not a plain JSON number.`);
  }
}

/** Typed decimal text ("1,250.50", "+5", ".5") as a number, or as exact text when a number would change it. */
export function toExactJsonNumber(typed: string): number | ExactJsonNumber {
  const match = /^([+-]?)0*(\d*)(?:\.(\d*))?$/.exec(typed.trim().replace(/,/g, ""));
  if (!match || (match[2] === "" && !/\d/.test(typed))) return Number(typed);
  const text = `${match[1] === "-" ? "-" : ""}${match[2] || "0"}${match[3] ? `.${match[3]}` : ""}`;
  const number = Number(text);
  return equalExactDecimals(number, text) ? number : new ExactJsonNumber(text);
}

/** JSON.stringify for a request body that may hold {@link ExactJsonNumber} values. */
export function stringifyExactJson(value: unknown): string {
  return write(value) ?? "null";
}

function write(value: unknown): string | undefined {
  if (value instanceof ExactJsonNumber) return value.text;
  if (Array.isArray(value)) return `[${value.map((item) => write(item) ?? "null").join(",")}]`;
  if (typeof value === "object" && value !== null && !("toJSON" in value)) {
    const members = Object.entries(value).flatMap(([key, member]) => {
      const text = write(member);
      return text === undefined ? [] : [`${JSON.stringify(key)}:${text}`];
    });
    return `{${members.join(",")}}`;
  }
  return JSON.stringify(value);
}
