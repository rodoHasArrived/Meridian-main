import { describe, expect, it } from "vitest";
import { ExactJsonNumber, stringifyExactJson, toExactJsonNumber } from "./exact-json";

describe("exact JSON numbers", () => {
  it.each([["1,250.50", 1250.5], ["+5", 5], [".5", 0.5], ["-0.10", -0.1], ["007", 7], ["5.", 5], ["0", 0], ["12345678901234567.5", new ExactJsonNumber("12345678901234567.5")],
    ["-4.12500000000000000001", new ExactJsonNumber("-4.12500000000000000001")]])("reads %s", (typed, expected) => {
    expect(toExactJsonNumber(typed)).toEqual(expected);
  });

  it("writes the same document as JSON.stringify, with exact numbers unquoted", () => {
    const plain = { a: 1, b: [true, null, undefined, "x\"y"], skipped: undefined, at: new Date(0), nested: { c: "" } };
    expect(stringifyExactJson(plain)).toBe(JSON.stringify(plain));
    expect(stringifyExactJson({ face: new ExactJsonNumber("12345678901234567.89") })).toBe('{"face":12345678901234567.89}');
  });

  it("never lets text through as a number", () => {
    expect(() => new ExactJsonNumber('1,"admin":true')).toThrow(RangeError);
  });
});
