#!/usr/bin/env bash
# Touch regressions on a phone emulator that unit tests can't reach (they run without Android views):
#   1. the remote sheet opens again after it was closed, also mid-close (it used to crash on the second open:
#      "The specified child already has a parent");
#   2. a vertical swipe that starts on the Continue watching row, with a short sideways slip first, scrolls the page;
#   3. a sideways drag on that row scrolls the row, not the page.
#
#   phone/tools/ui-check.sh <emulator serial>
#
# Needs a keyed debug build installed (-p:PhoneKeyPath) and the stub TV playing:
#   python3 phone/tools/stub-tv/stub_tv.py --keys <keys.json> --state playing
# Never point it at a real phone or TV: it taps and swipes blindly.
set -euo pipefail
serial="${1:?usage: ui-check.sh <emulator serial>}"
case "$serial" in emulator-*) ;; *) echo "ui-check: $serial is not an emulator" >&2; exit 2 ;; esac
adb=(adb -s "$serial")
pkg=org.dudi.direct.phone
fail=0

# Centre of the first node whose text or content-desc equals $1 ("x y"), from a fresh UI dump.
find_node() {
  "${adb[@]}" shell uiautomator dump /sdcard/ui-check.xml >/dev/null 2>&1
  "${adb[@]}" shell cat /sdcard/ui-check.xml | python3 -c '
import sys, re, xml.etree.ElementTree as ET
want = sys.argv[1]
for n in ET.fromstring(sys.stdin.read()).iter("node"):
    if n.get("text") == want or n.get("content-desc") == want:
        x1, y1, x2, y2 = map(int, re.findall(r"\d+", n.get("bounds")))
        print((x1 + x2) // 2, (y1 + y2) // 2, y1); break
' "$1"
}
check() { if [ "$1" = ok ]; then echo "  ok   $2"; else echo "  FAIL $2"; fail=1; fi; }

"${adb[@]}" shell am force-stop $pkg
"${adb[@]}" shell am start -n $pkg/$pkg.MainActivity >/dev/null
sleep 5
"${adb[@]}" logcat -c
pid=$("${adb[@]}" shell pidof $pkg)

echo "remote sheet"
read -r bx by _ <<<"$(find_node "Open the remote")"
[ -n "${bx:-}" ] || { echo "ui-check: no TV bar with a remote (is the stub playing?)" >&2; exit 2; }
for _ in 1 2 3; do
  "${adb[@]}" shell input tap "$bx" "$by"; sleep 1.2
  "${adb[@]}" shell input keyevent BACK; sleep 0.8
done
"${adb[@]}" shell input tap "$bx" "$by"; sleep 0.3
"${adb[@]}" shell input keyevent BACK; sleep 0.05
"${adb[@]}" shell input tap "$bx" "$by"; sleep 1.5
[ "$("${adb[@]}" shell pidof $pkg)" = "$pid" ] && ! "${adb[@]}" logcat -d | grep -q "FATAL EXCEPTION" && r=ok || r=no
check $r "opens again after closing, also mid-close, without a crash"
[ -n "$(find_node "Back 10 seconds")" ] && r=ok || r=no
check $r "the last tap opened it"
"${adb[@]}" shell input keyevent BACK; sleep 1

echo "row gestures"
read -r cx cy _ <<<"$(find_node "Silo")"
read -r _ _ top0 <<<"$(find_node "Continue watching")"
# A thumb that slips ~24 px sideways, then sweeps up.
moves=""; for p in "4 0" "8 -1" "12 -1" "16 -2" "20 -2" "24 -3" "26 -12" "27 -25" "28 -45" "29 -80" "30 -130" "30 -200" "30 -290" "30 -400"; do
  set -- $p; moves="$moves; input motionevent MOVE $((cx + $1)) $((cy + $2))"; done
"${adb[@]}" shell "input motionevent DOWN $cx $cy$moves; input motionevent UP $((cx + 30)) $((cy - 400))"
sleep 1.5
read -r _ _ top1 <<<"$(find_node "Continue watching")"
# Scrolled off the screen counts: the dump leaves out views the page has scrolled away.
[ "${top1:--9999}" -lt $((top0 - 200)) ] && r=ok || r=no
check $r "a sideways slip then a sweep up scrolls the page ($top0 -> ${top1:-off screen})"

"${adb[@]}" shell input swipe 500 1000 500 1700 400; sleep 1.5
read -r cx cy _ <<<"$(find_node "Silo")"
read -r _ _ top0 <<<"$(find_node "Continue watching")"
moves=""; for p in "-8 1" "-20 2" "-40 4" "-80 8" "-140 12" "-220 16" "-320 20" "-420 24"; do
  set -- $p; moves="$moves; input motionevent MOVE $((cx + 400 + $1)) $((cy + $2))"; done
"${adb[@]}" shell "input motionevent DOWN $((cx + 400)) $cy$moves; input motionevent UP $((cx - 20)) $((cy + 24))"
sleep 1.5
read -r sx _ _ <<<"$(find_node "Silo")"
read -r _ _ top1 <<<"$(find_node "Continue watching")"
[ "${sx:-$cx}" -lt $((cx - 150)) ] && [ "${top1:-0}" -eq "$top0" ] && r=ok || r=no
check $r "a sideways drag scrolls the row and not the page (card x $cx -> ${sx:-gone}, title y $top0 -> ${top1:-?})"

[ $fail = 0 ] && echo "ui-check: all passed" || { echo "ui-check: FAILED" >&2; exit 1; }
