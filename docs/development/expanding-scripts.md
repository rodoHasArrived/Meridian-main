# Expanding Documentation Scripts

Before adding a script, check the [script catalog](../../build/scripts/docs/README.md)
and [automation guide](documentation-automation.md) for an existing owner. Extend the
existing generator when the output represents the same facts. Check the
[delivery rules](../engineering/generated-output-delivery.md) before adding a tracked output.

## Script Template

Keep the entry point in `build/scripts/docs/`. Use
[`common.py`](../../build/scripts/docs/common.py) for repository paths, exclusions,
deterministic text output and summaries. This example writes a count of the documentation
scripts directly in that directory. It works from any working directory when saved beside
`common.py`.

```python
#!/usr/bin/env python3
"""Count documentation scripts. Run with --summary or --output PATH."""

from pathlib import Path

from common import build_arg_parser, repo_root, write_text_if_changed


def main() -> int:
    parser = build_arg_parser(__doc__)
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    directory = repo_root(args.root) / "build/scripts/docs"
    if not directory.is_dir():
        parser.error(f"Missing directory {directory}")
    count = sum(path.is_file() for path in directory.glob("*.py"))
    report = f"Documentation scripts counted {count}"
    if args.output:
        write_text_if_changed(args.output, report)
    if args.summary or not args.output:
        print(report)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
```

Keep dependencies minimal. Use type hints, describe inputs in `--help`, send errors to
stderr and exit nonzero on invalid inputs. For generated Markdown include the generator
name and follow the owning lane's source-hash rules. Avoid timestamps in deterministic views.

## Integrating with Local Tooling

For documentation command checks, [workflow_commands.py](../../build/scripts/docs/workflow_commands.py)
discovers literal Make targets and files under `scripts/` and `build/scripts/`. The workflow
manifest selects Python, shell and PowerShell scripts. The parity checker also checks other
workflow inputs. Keep the Markdown parsing and diagnostics specific to each check.

Expose frequently used commands through an existing automation entry point or a maintained
Make target. Update the [script catalog](../../build/scripts/docs/README.md) and link the
task from the automation guide. Changes to CI governance require separate owner review.

## Testing

Test the help path and write a sample outside the reviewed documentation tree. For example,
run this existing generator from the repository root in Bash:

```bash
python3 build/scripts/docs/generate-structure-docs.py --help
mkdir -p artifacts/docs
python3 build/scripts/docs/generate-structure-docs.py --output artifacts/docs/structure-preview.md
test -s artifacts/docs/structure-preview.md
make verify-docs
```

Run the same checks on the new entry point. Add a fixture for missing input and compare two
runs on unchanged input. For a command checker, include a misspelled command and verify
that it fails. A passing documentation check alone does not prove the example ran.
