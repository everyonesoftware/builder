#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.."

mode=${1:-all}
if (( $# > 1 )); then mode=invalid; fi
case "$mode" in
  all) project=Builder.slnx ;;
  core) project=tests/Builder.Core.Tests ;;
  windows) project=tests/Builder.Windows.Tests ;;
  *) printf 'Usage: bash scripts/check.sh [all|core|windows]\n' >&2; exit 2 ;;
esac

dotnet build "$project" -c Release --nologo
if [[ $mode != windows ]]; then
  dotnet tests/Builder.Core.Tests/bin/Release/net10.0/Builder.Core.Tests.dll
fi
if [[ $mode != core ]]; then
  dotnet tests/Builder.Windows.Tests/bin/Release/net10.0-windows/Builder.Windows.Tests.dll --render-only
fi
if [[ $mode == all ]]; then
  node --test tests/release.test.mjs
fi
