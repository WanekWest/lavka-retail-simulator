#!/usr/bin/env bash
set -euo pipefail
task_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$task_root"
if ! command -v dotnet >/dev/null 2>&1; then
  echo "Install the official .NET 10 SDK, then run scripts/start.sh again."
  exit 2
fi
echo "Open http://127.0.0.1:5080 after the server has started."
exec dotnet run --project src/Lavka.Server --configuration Release -- --urls http://127.0.0.1:5080
