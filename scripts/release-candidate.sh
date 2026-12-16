#!/usr/bin/env bash
set -euo pipefail

valid_tag() {
  [[ "$1" =~ ^v[0-9]+\.[0-9]+\.[0-9]+-rc\.[1-9][0-9]*$ ]]
}

validate() {
  local tag="$1" file="$2" heading
  valid_tag "$tag" || { echo "Invalid release candidate tag." >&2; return 1; }
  [[ -f "$file" ]] || { echo "Release notes are missing." >&2; return 1; }
  for heading in "# MODA $tag" "## Changes" "## Verification" "## Migrations" "## Recovery"; do
    grep -Fxq -- "$heading" "$file" || { echo "Release notes lack a required heading." >&2; return 1; }
  done
}

plan() {
  local sha="$1" paths path tag="" count=0
  [[ "$sha" =~ ^([0-9a-f]{40}|[0-9a-f]{64})$ ]] || { echo "Invalid commit ID." >&2; return 1; }
  git rev-parse --verify "$sha^{commit}" >/dev/null
  if git rev-parse --verify "$sha^1" >/dev/null 2>&1; then
    paths="$(git diff-tree --no-commit-id --name-only --diff-filter=A -r "$sha^1" "$sha" -- docs/releases)"
  else
    paths="$(git diff-tree --root --no-commit-id --name-only --diff-filter=A -r "$sha" -- docs/releases)"
  fi
  [[ -n "$paths" ]] || return 0
  while IFS= read -r path; do
    ((count += 1))
    [[ "$path" =~ ^docs/releases/(v[0-9]+\.[0-9]+\.[0-9]+-rc\.[1-9][0-9]*)\.md$ ]] ||
      { echo "Invalid release notes path." >&2; return 1; }
    tag="${BASH_REMATCH[1]}"
    validate "$tag" "$path"
  done <<< "$paths"
  [[ "$count" == 1 ]] || { echo "Exactly one candidate may be published per commit." >&2; return 1; }
  printf '%s\n' "$tag"
}

case "${1:-}" in
  validate) [[ "$#" == 3 ]] || exit 2; validate "$2" "$3" ;;
  plan) [[ "$#" == 2 ]] || exit 2; plan "$2" ;;
  *) echo "Usage: release-candidate.sh validate TAG FILE | plan COMMIT" >&2; exit 2 ;;
esac
