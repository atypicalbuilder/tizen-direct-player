#!/usr/bin/env bash
# Build, install and launch the Android TV app on the emulator or a TV, then forward the agent API port.
#
#   scripts/android-dev.sh                  the running emulator, Debug (a real TV is only ever targeted with -s)
#   scripts/android-dev.sh -s <serial>      a specific device (e.g. a TV paired over Wi-Fi: adb devices -l)
#   scripts/android-dev.sh --release        Release build (what the TV should run for smoothness checks)
#   scripts/android-dev.sh --no-build       reinstall the last build
#
# Picks the ABI from the device (arm64 for the Mac emulator and 64-bit sticks, arm for 32-bit TVs).
# API keys: like the Samsung build, -p:ApiKeysPath embeds artifacts/ru7100-api-keys.json when it exists.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
cd "$root"
serial=""; config=Debug; build=1
while [ $# -gt 0 ]; do
  case "$1" in
    -s) serial="$2"; shift 2 ;;
    --release) config=Release; shift ;;
    --no-build) build=0; shift ;;
    *) echo "unknown option: $1" >&2; exit 2 ;;
  esac
done
adbs=(adb); [ -n "$serial" ] && adbs=(adb -s "$serial")
# Safety: without -s, only an emulator is a valid target, so a TV that happens to be paired is never installed to.
if [ -z "$serial" ]; then
  serial="$(adb devices | awk '$2=="device" && $1 ~ /^emulator-/ {print $1; exit}')"
  if [ -z "$serial" ]; then echo "android-dev.sh: no emulator running; pass -s <serial> to target a real device" >&2; exit 1; fi
  adbs=(adb -s "$serial")
fi
abi="$("${adbs[@]}" shell getprop ro.product.cpu.abilist | tr -d '\r')"
case "$abi" in arm64-v8a*) rid=android-arm64 ;; *) rid=android-arm ;; esac
artifacts="${RU7100_ARTIFACTS:-$root/artifacts}"
keys=()
[ -f "$artifacts/ru7100-api-keys.json" ] && keys=(-p:ApiKeysPath="$artifacts/ru7100-api-keys.json")
if [ "$build" = 1 ]; then
  dotnet build android/Direct.Android.csproj -c "$config" -p:RuntimeIdentifier="$rid" ${keys[@]+"${keys[@]}"} --nologo -v quiet
fi
apk="android/bin/$config/net10.0-android/$rid/org.dudi.direct-Signed.apk"
"${adbs[@]}" install -r "$apk" | tail -1
"${adbs[@]}" shell am force-stop org.dudi.direct
activity="$("${adbs[@]}" shell cmd package resolve-activity --brief org.dudi.direct | tail -1 | tr -d '\r')"
"${adbs[@]}" shell am start -W -n "$activity" | grep -E 'Status|TotalTime' || true
"${adbs[@]}" forward tcp:45551 tcp:45551 >/dev/null
for _ in $(seq 1 40); do
  if curl -s -m 1 -o /dev/null http://127.0.0.1:45551/; then echo "API up on http://127.0.0.1:45551"; exit 0; fi
  sleep 0.5
done
echo "app launched ($rid, $config); the API did not answer on 45551 (it is off without API keys)"
