# Documentation Health Dashboard

_Auto-generated from canonical JSON payload._
_Generated: 1970-01-01T00:00:00+00:00_
Data sources: `repo markdown (*.md)`, `file modification metadata`


> Auto-generated documentation health report. Do not edit manually.
> Last updated: 1970-01-01T00:00:00+00:00

## Overall Health Score

```text
  [##########################----] 87/100
  Rating: Good
```

## Score Breakdown

### Orphaned files

- Value: **24%**
- Weight: 30 pts. Fewer orphaned files is better.

### Files without headings

- Value: **18%**
- Weight: 25 pts. All files should have at least one heading.

### Stale files (>90 days)

- Value: **0%**
- Weight: 20 pts. Files updated within the last 90 days.

### TODO/FIXME markers per 1,000 lines

- Value: **1**
- Weight: 15 pts. Lower density of TODO/FIXME markers.

### Average file size at least 20 lines

- Value: **yes**
- Weight: 10 pts. Files averaging at least 20 lines.

## Absolute Counts and File Lists

This committed baseline reports the score and whole-percent ratios only. Absolute counts
(files, lines, orphans, files without headings, stale files, TODO markers) and the file
lists change whenever a pull request adds or removes a Markdown file, so tracking them made
parallel pull requests conflict here. They still feed the score. Run the generator with
`--summary` to print the counts, or with `--details-json-output` to write the counts and
file lists to an untracked path. CI writes `artifacts/docs/doc-health-details.json`.

---

_This file is auto-generated. Do not edit manually._
