#!/usr/bin/env bash
# Runner test command. Args are test file paths; each file's name (minus .cs) is a class name filter.
# No args = full unit suite. Run from the repo root.
set -e
export DOTNET_ROLL_FORWARD=Major
PROJ=api/tests/HamptonHawksPlantSales.Tests/HamptonHawksPlantSales.Tests.csproj
if [ $# -eq 0 ]; then exec dotnet test "$PROJ" --nologo -v q; fi
f=""
for p in "$@"; do c=$(basename "$p" .cs); f="${f:+$f|}FullyQualifiedName~$c"; done
exec dotnet test "$PROJ" --nologo -v q --filter "$f"
