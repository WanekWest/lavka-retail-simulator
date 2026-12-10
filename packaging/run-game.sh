#!/usr/bin/env bash
set -euo pipefail
lavka_package_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
cd "$lavka_package_root"
if ! command -v dotnet >/dev/null 2>&1; then
  echo "Install ASP.NET Core Runtime 10 or .NET SDK 10. See README-RUN.md."
  exit 2
fi
echo "Open http://127.0.0.1:5080 after the server has started."
echo "Keep this window open. Press Ctrl+C to stop."
exec dotnet Lavka.Server.dll --urls http://127.0.0.1:5080
