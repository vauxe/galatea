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
dotnet build galatea.slnx -v quiet || exit 1
code=0
for proj in Core Runtime App; do
  echo "── Galatea.$proj.Tests ──"
  dotnet run --project "tests/Galatea.$proj.Tests" --no-build -- "$@" || code=1
done
exit $code
