#!/usr/bin/env bash
# The merge gate: nothing lands on main unless every step passes.
#
#   scripts/check-all.sh            tests, Samsung (Tizen ElmSharp + NUI), Android TV Release, Phone Release
#   scripts/check-all.sh --fast     tests and Samsung (Tizen ElmSharp + NUI) only
#   scripts/check-all.sh --compile  tests, Samsung (Tizen ElmSharp + NUI), Android TV Debug, Phone Debug
#
# Independent jobs run in parallel into temporary logs (cleaned up on exit). The two Tizen builds share
# probe/obj and probe/bin, so they run sequentially inside one job.
#
# The Tizen build proves shared code still compiles under the Samsung's limits (C# 8.0, Newtonsoft 12.0.x, the
# tizen50 framework). The Android TV and phone builds need the .NET android workload; each runs when its project
# exists. The phone build carries no key (a keyed build is the owner's, made with -p:PhoneKeyPath).
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
cd "$root"

mode="full"
for arg in "$@"; do
  case "$arg" in
    --fast) mode="fast" ;;
    --compile) mode="compile" ;;
    -h|--help)
      printf 'usage: %s [--fast | --compile]\n' "$0"
      exit 0
      ;;
    *)
      printf 'usage: %s [--fast | --compile]\n' "$0" >&2
      exit 2
      ;;
  esac
done

android_cfg="Release"
[ "$mode" = "compile" ] && android_cfg="Debug"

need_android=0
if [ "$mode" != "fast" ] && { [ -f android/Direct.Android.csproj ] || [ -f phone/Direct.Phone.csproj ]; }; then
  need_android=1
  if ! dotnet workload list 2>/dev/null | grep -q '^android'; then
    echo "check-all: the .NET android workload is not installed; run 'dotnet workload install android'" >&2
    exit 1
  fi
fi

tmpdir="$(mktemp -d "${TMPDIR:-/tmp}/ru7100-check-all.XXXXXX")"
trap 'rm -rf "$tmpdir"' EXIT

now_ms() { perl -MTime::HiRes=time -e 'printf "%d", time*1000'; }
fmt_s() { perl -e 'printf "%.1fs", ($ARGV[0] - $ARGV[1]) / 1000' "$1" "$2"; }

started="$(now_ms)"
printf 'check-all (%s): launching jobs in parallel...\n' "$mode"

job_ids=()
job_labels=()
job_pids=()

start_job() {
  local id="$1" label="$2" cmd="$3"
  local log="$tmpdir/$id.log"
  job_ids+=("$id")
  job_labels+=("$label")
  (
    t0="$(now_ms)"
    if bash -c "$cmd" >"$log" 2>&1; then
      rc=0
    else
      rc=$?
    fi
    t1="$(now_ms)"
    if [ "$rc" -eq 0 ]; then
      printf '  [PASS %6s] %s\n' "$(fmt_s "$t1" "$t0")" "$label"
    else
      printf '  [FAIL %6s] %s\n' "$(fmt_s "$t1" "$t0")" "$label" >&2
    fi
    exit "$rc"
  ) &
  job_pids+=("$!")
}

start_job "tests" "tests" \
  "dotnet test tests --nologo -v quiet"

# ElmSharp and NUI both compile probe/Ru7100Probe.csproj into probe/obj and probe/bin, so keep them sequential.
start_job "tizen" "Samsung TV builds (tizen50 ElmSharp -> NUI)" \
  "printf '== Samsung TV build (tizen50)\n' && dotnet build probe/Ru7100Probe.csproj -c Release --nologo -v quiet && printf '\n== Samsung TV NUI build (tizen50, UseNui=true)\n' && dotnet build probe/Ru7100Probe.csproj -c Release -p:UseNui=true --nologo -v quiet"

if [ "$need_android" = 1 ] && [ -f android/Direct.Android.csproj ]; then
  start_job "android" "Android TV build ($android_cfg)" \
    "dotnet build android/Direct.Android.csproj -c $android_cfg --nologo -v quiet"
fi

if [ "$need_android" = 1 ] && [ -f phone/Direct.Phone.csproj ]; then
  start_job "phone" "Phone build ($android_cfg)" \
    "dotnet build phone/Direct.Phone.csproj -c $android_cfg --nologo -v quiet"
fi

failed=()
for i in "${!job_pids[@]}"; do
  if ! wait "${job_pids[$i]}"; then
    failed+=("$i")
  fi
done

ended="$(now_ms)"
if [ "${#failed[@]}" -gt 0 ]; then
  for i in "${failed[@]}"; do
    printf '\n=== FAILED: %s ===\n' "${job_labels[$i]}" >&2
    cat "$tmpdir/${job_ids[$i]}.log" >&2
  done
  printf '\ncheck-all: FAILED (%d job(s) failed in %s)\n' "${#failed[@]}" "$(fmt_s "$ended" "$started")" >&2
  exit 1
fi

printf 'check-all: all steps passed in %s\n' "$(fmt_s "$ended" "$started")"
