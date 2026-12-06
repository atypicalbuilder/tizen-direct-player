#!/usr/bin/env bash
# The merge gate: nothing lands on main unless every step passes.
#
#   scripts/check-all.sh            tests, Samsung (Tizen) build, Android TV build, phone build
#   scripts/check-all.sh --fast     tests and the Tizen build only
#
# The Tizen build proves shared code still compiles under the Samsung's limits (C# 8.0, Newtonsoft 12.0.x, the
# tizen50 framework). The Android TV and phone builds need the .NET android workload; each runs when its project
# exists. The phone build carries no key (a keyed build is the owner's, made with -p:PhoneKeyPath).
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
cd "$root"
fast=0
[ "${1:-}" = "--fast" ] && fast=1

step() { printf '\n== %s\n' "$1"; }
fail() { printf '\ncheck-all: FAILED at %s\n' "$1" >&2; exit 1; }

step "tests"
dotnet test tests --nologo -v quiet || fail "tests"

step "Samsung TV build (tizen50)"
dotnet build probe/Ru7100Probe.csproj -c Release --nologo -v quiet || fail "Tizen build"

step "Samsung TV NUI build (tizen50, UseNui=true)"
dotnet build probe/Ru7100Probe.csproj -c Release -p:UseNui=true --nologo -v quiet || fail "Tizen NUI build"

if [ "$fast" = 0 ] && [ -f android/Direct.Android.csproj ]; then
  if dotnet workload list 2>/dev/null | grep -q '^android'; then
    step "Android TV build"
    dotnet build android/Direct.Android.csproj -c Release --nologo -v quiet || fail "Android build"
  else
    echo "check-all: the .NET android workload is not installed; run 'dotnet workload install android'" >&2
    fail "Android build"
  fi
fi

if [ "$fast" = 0 ] && [ -f phone/Direct.Phone.csproj ]; then
  if dotnet workload list 2>/dev/null | grep -q '^android'; then
    step "Phone build"
    dotnet build phone/Direct.Phone.csproj -c Release --nologo -v quiet || fail "Phone build"
  else
    echo "check-all: the .NET android workload is not installed; run 'dotnet workload install android'" >&2
    fail "Phone build"
  fi
fi

printf '\ncheck-all: all steps passed\n'
