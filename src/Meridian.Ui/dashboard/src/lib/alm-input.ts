// Send original decimal digits to the account API. A JS number may already have
// lost precision by the time the reviver sees it. Day counts remain integers.
const decimalKeys = new Set([
  "amount", "minimumreserve", "cleanpriceper100", "maxface",
  "annualeffectiverate", "flatannualeffectiverate", "projectedliabilityincreasepercent"
]);

export function parseAlmInput<T>(text: string, label: string): T {
  try {
    return JSON.parse(text, (key: string, value: unknown, context?: { source?: string }) => {
      if (typeof value !== "number") return value;
      const field = key.toLowerCase();
      const token = context?.source;
      if (field === "assetreceiptdelaydays" || field === "projectedliabilityaccelerationdays") {
        if (!token || !/^-?\d+$/.test(token) || !Number.isSafeInteger(value)) {
          throw new Error(`${label} requires ${key} in whole days. Use a quoted integer if needed.`);
        }
        return value;
      }
      if (!decimalKeys.has(field)) return value;
      if (!token || /e/i.test(token)) {
        throw new Error(`${label} requires ${key} as a quoted plain decimal in this browser. Enter the full value without an exponent.`);
      }
      return token;
    });
  } catch (error) {
    if (error instanceof SyntaxError) throw new Error(`${label} must be valid JSON.`, { cause: error });
    throw error;
  }
}
