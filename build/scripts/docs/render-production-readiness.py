#!/usr/bin/env python3
"""Validate structured release work and render the compact production-readiness tracker."""
from __future__ import annotations

import argparse
import datetime as dt
import re
from pathlib import Path
from urllib.parse import urlsplit

from common import load_data, markdown_table, repo_root, write_text_if_changed

DATA = 'docs/roadmap/data/production-readiness.yml'
OUTPUT = 'docs/product/implementation-todo-list.md'
STATUSES = {'open', 'in_progress', 'implementation_complete', 'evidence_gated'}
RELEASE_STATUSES = {'open', 'complete'}
PROSE_CAPS = {'title': 200, 'owner': 160, 'remaining_gate': 320}
ITEM_FIELDS = set(PROSE_CAPS) | {'id', 'priority', 'status', 'release_status', 'decision_ids', 'evidence_links', 'pr_references', 'detail_anchor'}
PRIORITY_HEADINGS = {'P0': 'P0 — Release Blockers', 'P1': 'P1 — Required Hardening and Acceptance', 'P2': 'P2 — Cleanup After Critical Migrations'}


def validate_data(root: Path) -> list[str]:
    """Return fail-closed validation errors; callable by the canonical roadmap validator."""
    path = root / DATA
    if not path.is_file():
        return [f'{DATA}: missing registry']
    data = load_data(path)
    if not isinstance(data, dict):
        return [f'{DATA}: expected mapping']
    errors: list[str] = []
    if set(data) != {'schema', 'registry', 'items', 'detail_sections'}:
        errors.append('unexpected or missing top-level fields')
    if data.get('schema') != {'id': 'meridian.production-readiness', 'version': '1.0.0', 'minimum_renderer_version': '1.0.0'}:
        errors.append('unsupported production-readiness schema header')
    registry = data.get('registry')
    if not isinstance(registry, dict):
        return errors + ['missing registry metadata']
    if set(registry) != {'reviewed', 'migration_snapshot', 'baseline_commit', 'release_status', 'release_commit'}:
        errors.append('unexpected or missing registry fields')
    snapshot = registry.get('migration_snapshot')
    if not isinstance(snapshot, str) or not snapshot.startswith('docs/product/history/') or not (root / snapshot).is_file():
        errors.append('migration_snapshot must identify the retained local detail snapshot')
    if not re.fullmatch(r'[0-9a-f]{40}', str(registry.get('baseline_commit', ''))):
        errors.append('baseline_commit must be a full commit SHA')
    try:
        dt.date.fromisoformat(str(registry.get('reviewed', '')))
    except ValueError:
        errors.append('reviewed must be an ISO date')
    if not isinstance(registry.get('release_status'), str) or registry['release_status'] not in {'blocked', 'ready'}:
        errors.append('invalid registry release_status')
    if registry.get('release_commit') is not None and not re.fullmatch(r'[0-9a-f]{40}', str(registry['release_commit'])):
        errors.append('release_commit must be null or a full commit SHA')
    items = data.get('items')
    if not isinstance(items, list) or not items:
        return errors + ['items must be a non-empty list']
    seen: set[str] = set()
    for item in items:
        if not isinstance(item, dict):
            errors.append('item must be a mapping')
            continue
        ident = item.get('id')
        prefix = str(ident)
        if not isinstance(ident, str) or not re.fullmatch(r'PRD-\d{3}', ident) or ident in seen:
            errors.append(f'{prefix}: invalid or duplicate ID')
        seen.add(str(ident))
        if set(item) != ITEM_FIELDS:
            errors.append(f'{prefix}: unexpected or missing fields')
        for field, cap in PROSE_CAPS.items():
            value = item.get(field)
            if not isinstance(value, str) or not value.strip() or len(value) > cap:
                errors.append(f'{prefix}: {field} must contain 1-{cap} characters')
        if not isinstance(item.get('priority'), str) or item['priority'] not in PRIORITY_HEADINGS:
            errors.append(f'{prefix}: invalid priority')
        if not isinstance(item.get('status'), str) or item['status'] not in STATUSES:
            errors.append(f'{prefix}: invalid status')
        if not isinstance(item.get('release_status'), str) or item['release_status'] not in RELEASE_STATUSES:
            errors.append(f'{prefix}: invalid release_status')
        for field in ('decision_ids', 'evidence_links', 'pr_references'):
            values = item.get(field)
            if not isinstance(values, list):
                errors.append(f'{prefix}: {field} must be a list')
                continue
            if field == 'pr_references':
                valid = all(isinstance(v, int) and not isinstance(v, bool) and v > 0 for v in values)
            elif field == 'decision_ids':
                valid = all(isinstance(v, str) and re.fullmatch(r'DEC-[A-Z0-9-]+', v) for v in values)
            else:
                valid = all(isinstance(v, str) and 0 < len(v) <= 512 for v in values)
                if valid:
                    for value in values:
                        target = urlsplit(value)
                        if target.scheme:
                            if target.scheme not in {'http', 'https'} or not target.netloc:
                                errors.append(f'{prefix}: invalid evidence URL {value}')
                        elif not value.startswith(('docs/', 'archive/', 'src/', 'tests/')):
                            errors.append(f'{prefix}: evidence must use repository-relative paths or HTTP URLs')
                        elif not (root / target.path).resolve().is_relative_to(root.resolve()):
                            errors.append(f'{prefix}: evidence target is outside repository {value}')
                        elif not (root / target.path).is_file():
                            errors.append(f'{prefix}: missing evidence target {value}')
            if not valid:
                errors.append(f'{prefix}: invalid {field}')
            elif len(values) != len(set(values)):
                errors.append(f'{prefix}: duplicate {field}')
        anchor = item.get('detail_anchor')
        if not isinstance(anchor, str) or not re.fullmatch(r'[a-z0-9-]+', anchor):
            errors.append(f'{prefix}: invalid detail_anchor')
        # A historical implementation grade never completes a release requirement. A future
        # closure must name the frozen release commit and retain actual evidence explicitly.
        if item.get('release_status') == 'complete':
            if not re.fullmatch(r'[0-9a-f]{40}', str(registry.get('release_commit', ''))):
                errors.append(f'{prefix}: completed release evidence needs the frozen release_commit')
            if not item.get('evidence_links'):
                errors.append(f'{prefix}: completed release evidence requires evidence_links')
    if registry.get('release_status') == 'ready' and any(item.get('priority') == 'P0' and item.get('release_status') != 'complete' for item in items if isinstance(item, dict)):
        errors.append('release remains blocked until every P0 row is complete on the same release commit')
    sections = data.get('detail_sections')
    if not isinstance(sections, list) or not sections:
        errors.append('detail_sections must retain compatibility anchors')
    else:
        anchors: set[str] = set()
        for section in sections:
            if not isinstance(section, dict) or set(section) != {'heading', 'level', 'anchor'}:
                errors.append('invalid detail section')
                continue
            if not isinstance(section['heading'], str) or not 0 < len(section['heading']) <= 160 or not isinstance(section['level'], int) or section['level'] not in {2, 3}:
                errors.append('invalid detail section heading')
            if not isinstance(section['anchor'], str) or not re.fullmatch(r'[\w-]+', section['anchor']) or section['anchor'] in anchors:
                errors.append('invalid or duplicate detail section anchor')
            anchors.add(section['anchor'])
        headings = [section.get('heading') for section in sections if isinstance(section, dict)]
        for heading in PRIORITY_HEADINGS.values():
            if headings.count(heading) != 1:
                errors.append(f'exactly one required priority section must be retained: {heading}')
        for item in items:
            if isinstance(item, dict) and item.get('detail_anchor') not in anchors:
                errors.append(f"{item.get('id')}: detail_anchor is not a retained section")
    return [f'{DATA}: {error}' for error in errors]


STATE_ORDER = ('in_progress', 'open', 'evidence_gated', 'implementation_complete')
NEEDS_IMPLEMENTATION = {'open', 'in_progress'}
P0_SPLIT = (
    ('Needs implementation', 'Source work is still required before release evidence can be gathered.', NEEDS_IMPLEMENTATION),
    ('Needs release-commit evidence only', 'Implementation is graded complete or evidence-gated; the remaining work is same-commit certification evidence.', set(STATUSES) - NEEDS_IMPLEMENTATION),
)
TABLE_HEADERS = ['ID', 'Scope', 'Owner', 'State', 'Remaining gate', 'References']


def _references(item: dict) -> str:
    refs = [f'`{d}`' for d in item['decision_ids']]
    refs += [f'[#{p}](https://github.com/rodoHasArrived/Meridian-main/pull/{p})' for p in item['pr_references']]
    for index, target in enumerate(item['evidence_links'], 1):
        url = target if urlsplit(target).scheme else '../../' + target
        refs.append(f'[E{index}]({url})')
    return ', '.join(refs) or '-'


def _state(item: dict) -> str:
    state = f"`{item['status']}`"
    if item['release_status'] == 'complete':
        state += ' · release complete'
    return state


def _table(items: list[dict]) -> str:
    ordered = sorted(items, key=lambda i: (STATE_ORDER.index(i['status']), i['id']))
    rows = [[f"`{i['id']}`", i['title'], i['owner'], _state(i), i['remaining_gate'], _references(i)] for i in ordered]
    return markdown_table(TABLE_HEADERS, rows)


def render(root: Path) -> str:
    errors = validate_data(root)
    if errors:
        raise ValueError('\n'.join(errors))
    data = load_data(root / DATA)
    registry = data['registry']
    items = data['items']
    snapshot = 'history/' + Path(registry['migration_snapshot']).name
    by_priority = {key: [i for i in items if i['priority'] == key] for key in PRIORITY_HEADINGS}
    open_p0 = sum(i['release_status'] != 'complete' for i in by_priority['P0'])
    release_commit = f"`{registry['release_commit']}`" if registry['release_commit'] else 'not frozen'

    parts = [
        '# Meridian Production-Readiness Master TODO\n\n',
        '<!-- Generated by build/scripts/docs/render-production-readiness.py; edit docs/roadmap/data/production-readiness.yml. -->\n\n',
        'The single list of work between current `main` and a certified Meridian release. Each row is one '
        'parent requirement; the detailed evidence, reservations and accepted scope behind every row live in the '
        f'[retained history snapshot]({snapshot}).\n\n',
        '## At a Glance\n\n',
        markdown_table(['Signal', 'Value'], [
            ['Production certification', f"**{registry['release_status']}**"],
            ['Open P0 release requirements', f'**{open_p0}** of {len(by_priority["P0"])}'],
            ['Last reviewed', registry['reviewed']],
            ['Release commit', release_commit],
            ['Historical certification baseline', f"`{registry['baseline_commit']}`"],
        ]) + '\n\n',
        'Rows by implementation state:\n\n',
    ]
    count_rows = []
    for key, heading in PRIORITY_HEADINGS.items():
        group = by_priority[key]
        count_rows.append([f'[{key}](#{_anchor(heading)})'] + [sum(i['status'] == s for i in group) for s in STATE_ORDER] + [len(group)])
    count_rows.append(['**Total**'] + [sum(i['status'] == s for i in items) for s in STATE_ORDER] + [len(items)])
    parts.append(markdown_table(['Priority'] + [f'`{s}`' for s in STATE_ORDER] + ['Total'], count_rows) + '\n\n')

    parts += [
        '## How to Read This Page\n\n',
        '- **Release gate.** Every P0 row must be complete on the same release commit. The supported deployment, '
        'authentication, tenancy, storage, provider, browser and WPF envelope must be explicit, and unsupported paths '
        'fail closed. Signed artifact/lifecycle, recovery, operator and required GitHub Actions evidence is retained '
        'for that commit. Historical green runs do not certify later changes.\n',
        '- **Implementation state** records the source grade: `open` (parent not started or not yet sliced), '
        '`in_progress` (a real slice has landed), `evidence_gated` (source is in place; certification evidence is the '
        'blocker), `implementation_complete` (source closure recorded).\n',
        '- **Release status** is tracked separately and every row stays open until the frozen release commit carries '
        'its evidence. An implementation-complete row is not a certified release.\n',
        '- Development verification uses reproducible synthetic evidence and the proportional '
        '[solo-developer workflow](../ai/solo-developer-workflow.md). Production certification is a separate release '
        'decision.\n\n',
    ]

    for key, heading in PRIORITY_HEADINGS.items():
        group = by_priority[key]
        parts.append(f'## {heading}\n\n')
        if key == 'P0':
            for title, blurb, states in P0_SPLIT:
                subset = [i for i in group if i['status'] in states]
                parts.append(f'### {title} ({len(subset)})\n\n{blurb}\n\n')
                parts.append((_table(subset) if subset else '_None._') + '\n\n')
        else:
            parts.append(_table(group) + '\n\n')
        anchor = next(s['anchor'] for s in data['detail_sections'] if s['heading'] == heading)
        parts.append(f'Detail: [{key} evidence and boundaries]({snapshot}#{anchor}).\n\n')

    # Former section headings collapse into one index so their detail stays one click away.
    parts.append('## Detailed History\n\n')
    parts.append(f'Every section below lives in the [retained history snapshot]({snapshot}); its boundary details remain '
                 'applicable unless an explicit later decision supersedes them.\n\n')
    under_parent = False
    for section in data['detail_sections']:
        link = f"[{section['heading']}]({snapshot}#{section['anchor']})"
        if section['level'] == 2:
            under_parent = True
            parts.append(f'- {link}\n')
        else:
            parts.append(('  - ' if under_parent else '- ') + link + '\n')
    parts.append('\n## Updating This Page\n\n')
    parts.append('Edit `docs/roadmap/data/production-readiness.yml`, then run '
                 '`python3 build/scripts/docs/render-production-readiness.py` (or `python build/python/cli/buildctl.py regen --fix`). '
                 'Record row changes and their evidence in the history snapshot. A release closure requires the frozen '
                 '`release_commit` and retained evidence links; the validator fails closed otherwise.\n')
    return ''.join(parts).rstrip() + '\n'


def _anchor(heading: str) -> str:
    """GitHub-style heading anchor."""
    return re.sub(r'[^\w\- ]', '', heading.lower()).replace(' ', '-')


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root', type=Path, default=repo_root())
    parser.add_argument('--summary', action='store_true')
    parser.add_argument('--check', action='store_true')
    args = parser.parse_args()
    try:
        expected = render(args.root)
    except ValueError as exc:
        print(exc)
        return 1
    output = args.root / OUTPUT
    if args.check:
        if not output.is_file() or output.read_text(encoding='utf-8') != expected:
            print(f'{OUTPUT}: generated tracker is out of date')
            return 1
    else:
        write_text_if_changed(output, expected)
    if args.summary:
        print('production-readiness registry valid; generated tracker current')
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
