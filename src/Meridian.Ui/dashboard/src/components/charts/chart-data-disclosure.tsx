import { useId, useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { ChartDataTable, type ChartAccessibleData } from "./chart-a11y";

/** Outside a fixed-height plot, expose the same table to sighted keyboard users on demand. */
export function ChartDataDisclosure({ data, label }: { data: ChartAccessibleData; label: string }) {
  const [visible, setVisible] = useState(false);
  const id = useId();
  return <>
    <Button type="button" variant="outline" size="sm" aria-expanded={visible} aria-controls={id}
      onClick={() => setVisible(!visible)}>{visible ? "Hide" : "Show"} {label} data</Button>
    <div id={id}>
      {visible ? <DenseDataTable<{ cells: ChartAccessibleData["rows"][number]; index: number }>
        ariaLabel={data.caption ?? label} emptyText="No observations"
        rows={data.rows.map((cells, index) => ({ cells, index }))} getRowId={row => String(row.index)}
        columns={data.columns.map((column, index) => ({
          id: String(index), label: column, rowHeader: index === 0, numeric: index > 0,
          render: row => row.cells[index]
        }))} /> : <ChartDataTable data={data} label={label} />}
    </div>
  </>;
}
