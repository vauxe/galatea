#!/usr/bin/env bash
# Run the whole Expecto suite — the three native test runners (Core, Runtime, App). Any arguments pass through to
# each runner, e.g.:
#   ./run-tests.sh                          # everything
#   ./run-tests.sh --filter-test-list unit  # CI-fast: the pure tests only (also: integration / e2e / live)
#   ./run-tests.sh --filter-test-list e2e
# LIVE e2e are Ignored unless GALATEA_E2E_LLM=1 + GALATEA_E2E_CONFIG=<abs path> (with the provider key env var) are set.
# The run / session tests are Unix-only and report Ignored off a Unix host.
set -uo pipefail
cd "$(dirname "$0")"
# Guard a mistyped --filter-test-list: Expecto reports "0 tests run" as SUCCESS, so a typo'd kind would otherwise pass
# green while testing nothing. Validate the kind up front against the known taxonomy.
args=("$@")
for i in "${!args[@]}"; do
  if [ "${args[$i]}" = "--filter-test-list" ]; then
    case "${args[$((i+1))]:-}" in
      unit|integration|e2e|live) ;;
      *) echo "run-tests.sh: unknown --filter-test-list '${args[$((i+1))]:-}' (expected: unit|integration|e2e|live)" >&2; exit 2 ;;
    esac
  fi
done
dotnet build galatea.slnx -v quiet -m:1 || exit 1
code=0
for proj in Core Runtime App; do
  echo "── Galatea.$proj.Tests ──"
  dotnet run --project "tests/Galatea.$proj.Tests" --no-build -- "$@" || code=1
done
exit $code
