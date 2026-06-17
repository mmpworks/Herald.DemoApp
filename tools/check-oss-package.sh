#!/usr/bin/env bash
#
# check-oss-package.sh — the standing forbidden-artifact assertion for the OSS
# Herald.DemoApp package. Every leak found in the clean-package work became a gate
# here, per the house rule "every bug becomes a regression test": this script FAILS
# (non-zero exit) if a packed .nupkg ever carries an artifact that must not ship in
# the Community tool.
#
# It is intentionally dumb and dependency-light: `unzip -l` the .nupkg, grep the file
# list against the forbidden set. No build, no restore — it inspects the actual shipped
# bytes, which is the only thing that proves the leak is closed.
#
# Usage:
#   tools/check-oss-package.sh path/to/Herald.DemoApp.<version>.nupkg
#
# In CI: run after `dotnet pack` of samples/DemoApp, pointed at the produced .nupkg.
#
# Forbidden set (the leak inventory from the 2026-06 clean-package sever):
#   - MMP.Licensing.dll                          engine IL (verifier + minter) — the moat
#   - *.pdb                                       private symbols (method/local/source names)
#   - Herald.RestApi.Contracts.Enterprise*        paid Enterprise contract surface
#   - NSec.Cryptography.dll / libsodium*          the crypto stack behind licensing/TesseraSeal
#   - spa/pro/**  +  "Pro Admin"                  the Pro two-tenant licensing-gate UI

set -euo pipefail

if [ "$#" -ne 1 ]; then
  echo "usage: $0 <path-to-.nupkg>" >&2
  exit 2
fi

NUPKG="$1"
if [ ! -f "$NUPKG" ]; then
  echo "FAIL: package not found: $NUPKG" >&2
  exit 2
fi

# The flat file list inside the package.
LIST="$(unzip -l "$NUPKG" | awk '{print $4}')"

fail=0

# Parallel arrays — labels carry parens / slashes, regexes carry alternation, so they
# must NOT share a delimiter. Index i pairs LABELS[i] with PATTERNS[i].
LABELS=(
  "engine IL (MMP.Licensing.dll)"
  "private symbols (*.pdb)"
  "Enterprise contract surface"
  "NSec.Cryptography"
  "libsodium native blob"
  "Pro SPA payload (spa/pro)"
  "Pro Admin page"
)
PATTERNS=(
  '(^|/)MMP\.Licensing\.dll$'
  '\.pdb$'
  'Herald\.RestApi\.Contracts\.Enterprise'
  'NSec'
  'libsodium'
  '(^|/)spa/pro/'
  'Pro Admin'
)

echo "Inspecting: $NUPKG"
echo "------------------------------------------------------------"
for i in "${!PATTERNS[@]}"; do
  regex="${PATTERNS[$i]}"
  label="${LABELS[$i]}"

  # A malformed pattern (grep parse error) must FAIL the gate, never silently pass.
  # grep -iE returns 0 = match, 1 = no-match, >1 = error. Distinguish error from no-match.
  set +e
  hits="$(printf '%s\n' "$LIST" | grep -iE -- "$regex")"
  rc=$?
  set -e
  if [ "$rc" -gt 1 ]; then
    echo "ERROR [$label]: pattern '$regex' failed to evaluate (grep rc=$rc). Failing closed."
    fail=1
    continue
  fi

  if [ -n "$hits" ]; then
    echo "LEAK [$label]:"
    printf '%s\n' "$hits" | sed 's/^/    /'
    fail=1
  else
    echo "OK   [$label] — absent"
  fi
done
echo "------------------------------------------------------------"

if [ "$fail" -ne 0 ]; then
  echo "RESULT: DIRTY — the OSS package carries forbidden artifacts (or a check failed). Failing the build."
  exit 1
fi

echo "RESULT: CLEAN — no forbidden artifacts in $NUPKG."
exit 0
