#!/usr/bin/env bash
# Optional chaining to a developer's own hooks in $GIT_COMMON_DIR/hooks.
#
# core.hooksPath=.githooks stops Git from running anything in .git/hooks. When the
# installer found such hooks, the developer chose either --skip-local-hooks (they stay
# disabled) or --chain-local-hooks, which sets meridian.hooks.chainLocal=true. With that
# setting the tracked hook runs the same-named local hook first, with the same
# arguments and standard input. The installer never moves, edits, or deletes them.

# Usage: meridian_run_local_hook <hook-name> [hook arguments...] [< stdin]
meridian_run_local_hook() {
  local name="$1"
  shift
  if [[ "$(git config --bool --get meridian.hooks.chainLocal 2>/dev/null || true)" != "true" ]]; then
    return 0
  fi
  local common_dir
  common_dir="$(git rev-parse --git-common-dir)"
  common_dir="$(cd "$common_dir" && pwd)"
  local hook="$common_dir/hooks/$name"
  if [[ ! -f "$hook" || ! -x "$hook" ]]; then
    return 0
  fi
  echo "${name}: running chained local hook ${hook}"
  local result=0
  "$hook" "$@" || result=$?
  if [[ $result -ne 0 ]]; then
    echo "${name}: chained local hook ${hook} failed with exit code ${result}." >&2
  fi
  return "$result"
}
