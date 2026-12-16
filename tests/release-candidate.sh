#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
script="$root/scripts/release-candidate.sh"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
git init -q "$tmp/repo"
git -C "$tmp/repo" -c user.name=Test -c user.email=test@example.invalid commit --allow-empty -qm initial
initial="$(git -C "$tmp/repo" rev-parse HEAD)"
[[ -z "$(cd "$tmp/repo" && bash "$script" plan "$initial")" ]]
mkdir -p "$tmp/repo/docs/releases"
notes="$tmp/repo/docs/releases/v0.1.0-rc.15.md"
cat > "$notes" <<'NOTES'
# MODA v0.1.0-rc.15

## Changes
Synthetic change.

## Verification
CI.

## Migrations
None.

## Recovery
Revert the deployment.
NOTES
bash "$script" validate v0.1.0-rc.15 "$notes"
if bash "$script" validate '../bad' "$notes" 2>/dev/null; then exit 1; fi
if bash "$script" validate v0.1.0-rc.16 "$notes" 2>/dev/null; then exit 1; fi
git -C "$tmp/repo" add docs/releases
git -C "$tmp/repo" -c user.name=Test -c user.email=test@example.invalid commit -qm candidate
candidate="$(git -C "$tmp/repo" rev-parse HEAD)"
[[ "$(cd "$tmp/repo" && bash "$script" plan "$candidate")" == v0.1.0-rc.15 ]]
git -C "$tmp/repo" switch -q -c merge-source
sed 's/v0.1.0-rc.15/v0.1.0-rc.16/g' "$notes" > "$tmp/repo/docs/releases/v0.1.0-rc.16.md"
git -C "$tmp/repo" add docs/releases
git -C "$tmp/repo" -c user.name=Test -c user.email=test@example.invalid commit -qm source
git -C "$tmp/repo" switch -q -c merge-target "$candidate"
git -C "$tmp/repo" -c user.name=Test -c user.email=test@example.invalid commit --allow-empty -qm target
git -C "$tmp/repo" -c user.name=Test -c user.email=test@example.invalid merge -q --no-ff -m merge merge-source
merged="$(git -C "$tmp/repo" rev-parse HEAD)"
[[ "$(cd "$tmp/repo" && bash "$script" plan "$merged")" == v0.1.0-rc.16 ]]
git -C "$tmp/repo" switch -q --detach "$candidate"
sed 's/v0.1.0-rc.15/v0.1.0-rc.16/g' "$notes" > "$tmp/repo/docs/releases/v0.1.0-rc.16.md"
sed 's/v0.1.0-rc.15/v0.1.0-rc.17/g' "$notes" > "$tmp/repo/docs/releases/v0.1.0-rc.17.md"
git -C "$tmp/repo" add docs/releases
git -C "$tmp/repo" -c user.name=Test -c user.email=test@example.invalid commit -qm invalid
invalid="$(git -C "$tmp/repo" rev-parse HEAD)"
if (cd "$tmp/repo" && bash "$script" plan "$invalid" >"$tmp/output" 2>"$tmp/error"); then exit 1; fi
grep -Fxq 'Exactly one candidate may be published per commit.' "$tmp/error"
printf 'Release candidate planning checks passed.\n'
