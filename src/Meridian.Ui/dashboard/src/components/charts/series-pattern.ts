/** Keep the legend and SVG stroke paired even in monochrome and forced colors. */
export function seriesPattern(line: { dashed?: boolean }, index: number) {
  if (line.dashed !== undefined) return line.dashed ? "5 4" : undefined;
  return [undefined, "8 3", "2 3", "8 3 2 3"][index % 4];
}
