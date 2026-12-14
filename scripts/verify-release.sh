#!/usr/bin/env bash
set -euo pipefail
node --test tests/release.test.mjs
if [[ ${GITHUB_EVENT_NAME:-pull_request} == pull_request ]]; then
  dotnet run --project tests/Builder.Core.Tests -c Release
fi