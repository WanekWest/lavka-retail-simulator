#!/usr/bin/env bash
set -euo pipefail
task_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$task_root"
mkdir -p artifacts
task_build_args=(-m:1 -p:UseSharedCompilation=false)
task_build_mode="standard TaskHost"
if [[ $# -eq 1 && "$1" == "--in-process" ]]; then
  task_build_args+=("-p:CustomBeforeMicrosoftCommonTargets=$task_root/scripts/verify-inprocess.targets")
  task_build_mode="in-process original Microsoft tasks (local IPC compatibility)"
elif [[ $# -ne 0 ]]; then
  echo "Usage: bash scripts/verify.sh [--in-process]"
  exit 2
fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export TESTINGPLATFORM_TELEMETRY_OPTOUT=1
run_checks() {
  if ! command -v dotnet >/dev/null 2>&1; then
    echo "BLOCKED: install the official .NET 10 SDK, then run this script again."
    return 2
  fi
  task_sdk="$(dotnet --version)" || return $?
  if [[ "$task_sdk" != 10.* ]]; then
    echo "BLOCKED: .NET 10 SDK required; selected SDK: $task_sdk"
    return 2
  fi
  echo "Verification build mode: $task_build_mode"
  # These are generated outputs only. A failed new run must not retain stale success artifacts.
  rm -rf -- artifacts/test-results artifacts/publish
  dotnet --info || return $?
  dotnet restore Lavka.slnx --locked-mode -m:1 || return $?
  dotnet build Lavka.slnx --configuration Release --no-restore "${task_build_args[@]}" || return $?
  dotnet run --project tests/Lavka.Tests --configuration Release --no-build -- \
    --output Detailed --no-ansi --progress off --show-live-output on \
    --report-xunit-xml --report-xunit-xml-filename lavka-tests.xml \
    --results-directory artifacts/test-results || return $?
  dotnet publish src/Lavka.Server --configuration Release --no-restore --output artifacts/publish "${task_build_args[@]}" || return $?
  echo "PASS: restore, build, executable tests and publish completed. Mode: $task_build_mode."
  echo "Browser acceptance is a separate step; see docs/verification/MANUAL_ACCEPTANCE.md."
}
# Wait for the logging process too, including when the SDK preflight fails.
set +e
run_checks 2>&1 | tee artifacts/verify.log
task_codes=("${PIPESTATUS[@]}")
if (( task_codes[0] != 0 )); then exit "${task_codes[0]}"; fi
exit "${task_codes[1]}"
