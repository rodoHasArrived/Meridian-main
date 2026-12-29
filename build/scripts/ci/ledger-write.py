#!/usr/bin/env python3
"""Write the scheduled-task ledger from a session that can push only to its own branch.

A cloud session may push only to its designated ``claude/<name>`` branch, so a scheduled
run cannot push ``claude/scheduled-task-ledger`` itself. This script gives it a write path
through the ``Ledger Write`` workflow (``.github/workflows/ledger-write.yml``):

1. ``pull`` downloads ``ledger/`` from the ledger branch into a local directory and records
   the commit and blob each file was read at.
2. The run edits those files in place (or adds new ones under ``ledger/``).
3. ``submit`` packs every changed, added, or deleted file with the blob it started from,
   dispatches the workflow on ``main``, and with ``--wait`` reports the run's conclusion.
4. The workflow runs ``apply`` on a checkout of the ledger branch: a file still at its base
   blob is replaced; a file another run changed meanwhile is merged three-way, and an
   overlapping edit fails the run instead of overwriting the other run's entry. It commits
   and pushes, re-applying on the new tip if another write landed first.

Only text files under ``ledger/`` can be written. ``pull`` and ``submit`` use the GitHub
REST API through ``gh api`` and need no git fetch of the ledger branch.
"""

from __future__ import annotations

import argparse
import base64
import datetime as dt
import gzip
import hashlib
import json
import os
import re
import subprocess
import sys
import tempfile
import time
import uuid
from dataclasses import dataclass
from pathlib import Path
from typing import Callable, Mapping, Sequence


LEDGER_BRANCH = "claude/scheduled-task-ledger"
LEDGER_DIR = "ledger"
WORKFLOW_FILE = "ledger-write.yml"
DISPATCH_REF = "main"
STATE_FILE = ".ledger-base.json"
PAYLOAD_VERSION = 1
# GitHub caps all workflow_dispatch inputs together at 65,535 characters.
MAX_PAYLOAD_CHARS = 60_000
MAX_FILE_BYTES = 512 * 1024
MAX_MESSAGE_CHARS = 5_000
PUSH_ATTEMPTS = 6
PATH_RE = re.compile(r"^ledger/(?:[A-Za-z0-9][A-Za-z0-9._-]*/){0,2}[A-Za-z0-9][A-Za-z0-9._-]*$")
REQUEST_ID_RE = re.compile(r"^[A-Za-z0-9._-]{1,64}$")
SHA_RE = re.compile(r"^[0-9a-f]{40}$")


class LedgerWriteError(Exception):
    """A request that cannot be applied as sent."""


@dataclass(frozen=True)
class FileChange:
    path: str
    base_blob: str | None
    content: str | None  # None deletes the file.


@dataclass(frozen=True)
class Request:
    base_commit: str
    message: str
    changes: tuple[FileChange, ...]


# --------------------------------------------------------------------------- shared


def git_blob_sha(data: bytes) -> str:
    return hashlib.sha1(b"blob %d\0" % len(data) + data).hexdigest()


def validate_path(path: str) -> str:
    if not PATH_RE.fullmatch(path) or ".." in path.split("/"):
        raise LedgerWriteError(f"{path!r} is not a file path under {LEDGER_DIR}/.")
    return path


def validate_text(path: str, data: bytes) -> str:
    if len(data) > MAX_FILE_BYTES:
        raise LedgerWriteError(f"{path} is {len(data)} bytes; the limit is {MAX_FILE_BYTES}.")
    if b"\0" in data:
        raise LedgerWriteError(f"{path} is not a text file.")
    try:
        return data.decode("utf-8")
    except UnicodeDecodeError as exc:
        raise LedgerWriteError(f"{path} is not UTF-8 text.") from exc


def validate_message(message: str) -> str:
    message = message.strip()
    first = message.splitlines()[0].strip() if message else ""
    if not first:
        raise LedgerWriteError("The commit message is empty.")
    if len(first) > 200 or len(message) > MAX_MESSAGE_CHARS:
        raise LedgerWriteError("The commit message is too long (subject 200, total 5,000 characters).")
    return message + "\n"


def encode_request(request: Request) -> str:
    document = {
        "version": PAYLOAD_VERSION,
        "base_commit": request.base_commit,
        "message": request.message,
        "files": [
            {"path": change.path, "base_blob": change.base_blob, "content": change.content}
            for change in request.changes
        ],
    }
    raw = json.dumps(document, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    return base64.b64encode(gzip.compress(raw, mtime=0)).decode("ascii")


def decode_request(payload: str) -> Request:
    try:
        raw = gzip.decompress(base64.b64decode(payload.strip(), validate=True))
        document = json.loads(raw.decode("utf-8"))
    except (ValueError, OSError, EOFError) as exc:
        raise LedgerWriteError("The payload is not a ledger write request.") from exc
    if not isinstance(document, dict) or document.get("version") != PAYLOAD_VERSION:
        raise LedgerWriteError("Unsupported ledger write request version.")
    base_commit = document.get("base_commit")
    if not isinstance(base_commit, str) or not SHA_RE.fullmatch(base_commit):
        raise LedgerWriteError("The request has no valid base commit.")
    files = document.get("files")
    if not isinstance(files, list) or not files:
        raise LedgerWriteError("The request changes no files.")
    changes: list[FileChange] = []
    seen: set[str] = set()
    for entry in files:
        if not isinstance(entry, dict):
            raise LedgerWriteError("Malformed file entry.")
        path = validate_path(str(entry.get("path", "")))
        if path in seen:
            raise LedgerWriteError(f"{path} appears twice.")
        seen.add(path)
        base_blob = entry.get("base_blob")
        if base_blob is not None and (not isinstance(base_blob, str) or not SHA_RE.fullmatch(base_blob)):
            raise LedgerWriteError(f"{path} has an invalid base blob.")
        content = entry.get("content")
        if content is not None:
            if not isinstance(content, str):
                raise LedgerWriteError(f"{path} has non-text content.")
            validate_text(path, content.encode("utf-8"))
        elif base_blob is None:
            raise LedgerWriteError(f"{path} is deleted but was never read.")
        changes.append(FileChange(path, base_blob, content))
    return Request(base_commit, validate_message(str(document.get("message", ""))), tuple(changes))


# --------------------------------------------------------------------------- session side


def gh_api(args: Sequence[str], *, stdin: str | None = None) -> str:
    result = subprocess.run(
        ["gh", "api", *args], input=stdin, text=True, capture_output=True, check=False
    )
    if result.returncode != 0:
        raise LedgerWriteError(f"gh api {' '.join(args[:3])} failed: {result.stderr.strip() or result.stdout.strip()}")
    return result.stdout


def default_repo() -> str:
    repo = os.environ.get("GITHUB_REPOSITORY")
    if repo:
        return repo
    url = subprocess.run(
        ["git", "remote", "get-url", "origin"], text=True, capture_output=True, check=False
    ).stdout.strip()
    match = re.search(r"github\.com[/:]([^/]+/[^/]+?)(?:\.git)?/?$", url)
    if not match:
        raise LedgerWriteError("Cannot tell the GitHub repository; pass --repo owner/name.")
    return match.group(1)


def command_pull(args: argparse.Namespace) -> int:
    repo = args.repo or default_repo()
    target = Path(args.dir)
    if (target / LEDGER_DIR).exists() and any((target / LEDGER_DIR).iterdir()) and not args.force:
        raise LedgerWriteError(f"{target / LEDGER_DIR} is not empty; pass --force to replace it.")
    commit = gh_api([f"repos/{repo}/commits/{LEDGER_BRANCH}", "--jq", ".sha"]).strip()
    if not SHA_RE.fullmatch(commit):
        raise LedgerWriteError(f"Unexpected commit id for {LEDGER_BRANCH}: {commit!r}")
    tree = json.loads(gh_api([f"repos/{repo}/git/trees/{commit}:{LEDGER_DIR}?recursive=1"]))
    if tree.get("truncated"):
        raise LedgerWriteError("The ledger tree listing was truncated.")
    blobs: dict[str, str] = {}
    ledger_root = target / LEDGER_DIR
    if ledger_root.exists():
        for old in sorted(ledger_root.rglob("*"), reverse=True):
            old.unlink() if old.is_file() or old.is_symlink() else old.rmdir()
    ledger_root.mkdir(parents=True, exist_ok=True)
    for entry in tree.get("tree", []):
        if entry.get("type") != "blob":
            continue
        path = f"{LEDGER_DIR}/{entry['path']}"
        blob = json.loads(gh_api([f"repos/{repo}/git/blobs/{entry['sha']}"]))
        data = base64.b64decode(blob["content"])
        destination = target / path
        destination.parent.mkdir(parents=True, exist_ok=True)
        destination.write_bytes(data)
        blobs[path] = entry["sha"]
    state = {"repo": repo, "branch": LEDGER_BRANCH, "commit": commit, "blobs": blobs}
    (target / STATE_FILE).write_text(json.dumps(state, indent=2) + "\n", encoding="utf-8")
    print(f"Pulled {len(blobs)} ledger files at {commit[:12]} into {ledger_root}")
    print(f"Edit them there, then run: python3 build/scripts/ci/ledger-write.py submit --dir {target} -m 'ledger: <task> <date>'")
    return 0


def collect_changes(target: Path, blobs: Mapping[str, str]) -> list[FileChange]:
    changes: list[FileChange] = []
    present: set[str] = set()
    ledger_root = target / LEDGER_DIR
    for file in sorted(ledger_root.rglob("*")) if ledger_root.exists() else []:
        if file.is_symlink():
            raise LedgerWriteError(f"{file} is a symlink; only regular files can be written.")
        if not file.is_file():
            continue
        path = validate_path(file.relative_to(target).as_posix())
        present.add(path)
        data = file.read_bytes()
        if blobs.get(path) == git_blob_sha(data):
            continue
        changes.append(FileChange(path, blobs.get(path), validate_text(path, data)))
    for path, blob in sorted(blobs.items()):
        if path not in present:
            changes.append(FileChange(path, blob, None))
    return changes


def find_run(repo: str, request_id: str, since: dt.datetime, timeout: float) -> dict | None:
    deadline = time.monotonic() + timeout
    created = since.strftime("%Y-%m-%dT%H:%M:%SZ")
    while time.monotonic() < deadline:
        listing = json.loads(gh_api([
            "-X", "GET", f"repos/{repo}/actions/workflows/{WORKFLOW_FILE}/runs",
            "-f", "event=workflow_dispatch", "-f", f"created=>={created}", "-f", "per_page=50",
        ]))
        for run in listing.get("workflow_runs", []):
            if request_id in (run.get("display_title") or run.get("name") or ""):
                return run
        time.sleep(5)
    return None


def command_submit(args: argparse.Namespace) -> int:
    target = Path(args.dir)
    state_path = target / STATE_FILE
    if not state_path.exists():
        raise LedgerWriteError(f"{state_path} is missing; run pull first.")
    state = json.loads(state_path.read_text(encoding="utf-8"))
    repo = args.repo or state["repo"]
    changes = collect_changes(target, state["blobs"])
    if not changes:
        print("No ledger changes to submit.")
        return 0
    request = Request(state["commit"], validate_message(args.message), tuple(changes))
    payload = encode_request(request)
    if len(payload) > MAX_PAYLOAD_CHARS:
        raise LedgerWriteError(
            f"The request is {len(payload)} characters after compression; the limit is {MAX_PAYLOAD_CHARS}. "
            "Submit fewer files at a time."
        )
    request_id = args.request_id or f"{dt.datetime.now(dt.timezone.utc):%Y%m%dT%H%M%S}-{uuid.uuid4().hex[:8]}"
    if not REQUEST_ID_RE.fullmatch(request_id):
        raise LedgerWriteError("--request-id may hold only letters, digits, dot, underscore and dash (at most 64).")
    for change in changes:
        kind = "delete" if change.content is None else ("add" if change.base_blob is None else "update")
        print(f"- {kind}: {change.path}")
    body = json.dumps({"ref": DISPATCH_REF, "inputs": {"request_id": request_id, "payload": payload}})
    if args.dry_run:
        print(f"Dry run: would dispatch {WORKFLOW_FILE} on {DISPATCH_REF} for request {request_id} ({len(payload)} characters).")
        return 0
    started = dt.datetime.now(dt.timezone.utc) - dt.timedelta(seconds=30)
    gh_api(["-X", "POST", f"repos/{repo}/actions/workflows/{WORKFLOW_FILE}/dispatches", "--input", "-"], stdin=body)
    print(f"Dispatched Ledger Write request {request_id}.")
    if not args.wait:
        return 0
    run = find_run(repo, request_id, started, timeout=120)
    if run is None:
        print("The dispatched run did not appear within 2 minutes; check the Ledger Write workflow.", file=sys.stderr)
        return 1
    print(f"Run: {run.get('html_url')}")
    deadline = time.monotonic() + args.wait_timeout
    while run.get("status") != "completed":
        if time.monotonic() > deadline:
            print("Timed out waiting for the run to finish.", file=sys.stderr)
            return 1
        time.sleep(10)
        run = json.loads(gh_api([f"repos/{repo}/actions/runs/{run['id']}"]))
    conclusion = run.get("conclusion")
    print(f"Conclusion: {conclusion}")
    if conclusion == "success":
        state_path.unlink()
        print("Written. Pull again before the next edit.")
        return 0
    print("Not written. Read the run log: a conflict means another run edited the same lines; pull and redo the edit.", file=sys.stderr)
    return 1


# --------------------------------------------------------------------------- workflow side


def git(repo_dir: Path, *args: str, check: bool = True, input_bytes: bytes | None = None) -> subprocess.CompletedProcess[bytes]:
    result = subprocess.run(["git", *args], cwd=repo_dir, input=input_bytes, capture_output=True, check=False)
    if check and result.returncode != 0:
        raise LedgerWriteError(f"git {' '.join(args)} failed: {result.stderr.decode(errors='replace').strip()}")
    return result


def merge_three_way(current: str, base: str, new: str, path: str) -> str:
    with tempfile.TemporaryDirectory() as scratch:
        files = []
        for name, text in (("current", current), ("base", base), ("new", new)):
            file = Path(scratch) / name
            file.write_text(text, encoding="utf-8", newline="")
            files.append(str(file))
        result = subprocess.run(
            ["git", "merge-file", "-p", "-L", "ledger branch", "-L", "base", "-L", "request", *files],
            capture_output=True, check=False,
        )
    if result.returncode != 0:
        raise LedgerWriteError(
            f"{path} changed on the ledger branch since it was pulled, and the edits overlap. "
            "Pull again and redo the edit."
        )
    return result.stdout.decode("utf-8")


def resolve_change(
    change: FileChange,
    current_blob: str | None,
    read_current: Callable[[], str],
    read_base: Callable[[], str],
) -> str | None:
    """Return the file's new content (None deletes it) for the current branch state."""
    if change.base_blob == current_blob:
        return change.content
    if change.content is None:
        if current_blob is None:
            return None
        raise LedgerWriteError(f"{change.path} was deleted in the request but changed on the ledger branch.")
    if current_blob is None:
        raise LedgerWriteError(f"{change.path} was deleted on the ledger branch since it was pulled.")
    if change.base_blob is None:
        raise LedgerWriteError(f"{change.path} was added on the ledger branch since it was pulled.")
    return merge_three_way(read_current(), read_base(), change.content, change.path)


def read_blob(repo_dir: Path, blob: str, base_commit: str) -> str:
    if git(repo_dir, "cat-file", "-e", blob, check=False).returncode != 0:
        git(repo_dir, "fetch", "--no-tags", "--depth=1", "origin", base_commit)
    return git(repo_dir, "cat-file", "blob", blob).stdout.decode("utf-8")


def apply_request(repo_dir: Path, request: Request) -> bool:
    """Apply the request to the working tree at HEAD; return whether anything changed."""
    for change in request.changes:
        listing = git(repo_dir, "ls-tree", "HEAD", "--", change.path).stdout.decode().strip()
        current_blob = None
        if listing:
            mode, kind, sha = listing.split("\t", 1)[0].split()
            if kind != "blob" or mode not in {"100644", "100755"}:
                raise LedgerWriteError(f"{change.path} is not a regular file on the ledger branch.")
            current_blob = sha
        content = resolve_change(
            change,
            current_blob,
            read_current=lambda sha=current_blob: read_blob(repo_dir, sha, request.base_commit),
            read_base=lambda sha=change.base_blob: read_blob(repo_dir, sha, request.base_commit),
        )
        destination = repo_dir / change.path
        if content is None:
            if destination.exists():
                git(repo_dir, "rm", "-q", "--", change.path)
        else:
            destination.parent.mkdir(parents=True, exist_ok=True)
            destination.write_text(content, encoding="utf-8", newline="")
            git(repo_dir, "add", "--", change.path)
    return git(repo_dir, "diff", "--cached", "--quiet", check=False).returncode != 0


def command_apply(args: argparse.Namespace) -> int:
    payload = os.environ.get(args.payload_env, "")
    request = decode_request(payload)
    repo_dir = Path(args.repo_dir).resolve()
    summary = [f"Ledger write request `{args.request_id}` from base {request.base_commit[:12]}:"]
    summary += [f"- `{c.path}` ({'delete' if c.content is None else 'write'})" for c in request.changes]
    for attempt in range(1, PUSH_ATTEMPTS + 1):
        git(repo_dir, "fetch", "--no-tags", "--depth=1", "origin", LEDGER_BRANCH)
        git(repo_dir, "reset", "-q", "--hard", "FETCH_HEAD")
        if not apply_request(repo_dir, request):
            summary.append("No change: the ledger branch already holds this content.")
            break
        git(repo_dir, "-c", "user.name=github-actions[bot]",
            "-c", "user.email=41898282+github-actions[bot]@users.noreply.github.com",
            "commit", "-q", "-F", "-", input_bytes=request.message.encode("utf-8"))
        pushed = git(repo_dir, "push", "origin", f"HEAD:refs/heads/{LEDGER_BRANCH}", check=False)
        if pushed.returncode == 0:
            head = git(repo_dir, "rev-parse", "HEAD").stdout.decode().strip()
            summary.append(f"Pushed {head[:12]} to `{LEDGER_BRANCH}` (attempt {attempt}).")
            break
        print(f"Push attempt {attempt} rejected; re-applying on the new tip.", file=sys.stderr)
        time.sleep(min(2 ** attempt, 20))
    else:
        raise LedgerWriteError(f"Could not push after {PUSH_ATTEMPTS} attempts.")
    text = "\n".join(summary)
    print(text)
    if os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as handle:
            handle.write(text + "\n")
    return 0


# --------------------------------------------------------------------------- cli


def parse_args(argv: Sequence[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    sub = parser.add_subparsers(dest="command", required=True)

    pull = sub.add_parser("pull", help="Download ledger/ from the ledger branch for editing.")
    pull.add_argument("--dir", required=True, help="Directory to hold ledger/ and the base record.")
    pull.add_argument("--repo", help="owner/name; defaults to the origin remote.")
    pull.add_argument("--force", action="store_true", help="Replace an earlier pull in --dir.")

    submit = sub.add_parser("submit", help="Send the edited files to the Ledger Write workflow.")
    submit.add_argument("--dir", required=True)
    submit.add_argument("-m", "--message", required=True, help="Commit message for the ledger branch.")
    submit.add_argument("--repo")
    submit.add_argument("--request-id")
    submit.add_argument("--wait", action="store_true", help="Wait for the run and exit with its result.")
    submit.add_argument("--wait-timeout", type=float, default=600)
    submit.add_argument("--dry-run", action="store_true")

    apply = sub.add_parser("apply", help="Workflow step: apply a request to a ledger branch checkout and push.")
    apply.add_argument("--repo-dir", required=True)
    apply.add_argument("--payload-env", default="LEDGER_PAYLOAD")
    apply.add_argument("--request-id", default="")
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> int:
    args = parse_args(argv)
    handlers = {"pull": command_pull, "submit": command_submit, "apply": command_apply}
    try:
        return handlers[args.command](args)
    except LedgerWriteError as exc:
        print(f"error: {exc}", file=sys.stderr)
        if os.environ.get("GITHUB_ACTIONS") == "true":
            print(f"::error title=Ledger write refused::{exc}")
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
