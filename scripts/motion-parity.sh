#!/usr/bin/env bash
# Motion parity: the Android stage's Java motion engine (android/Java/MotionCore.java) against the C# UiAnimator.
# 1. tests/Ui/MotionParityTraceTests.cs drives scripted target sequences through UiAnimator and writes every sampled
#    frame to JSON.
# 2. scripts/motion-parity/MotionParityReplay.java replays the same steps through MotionCore on a plain JVM and checks
#    each frame (same keys and stacking order, same IsAnimating, geometry within 1 px, opacity within 0.01), then the
#    right-to-left additions the C# animator does not have.
# Needs a JDK 11+ (javac/java on PATH, or JDK 21 from Homebrew).
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

java_bin=""
if command -v javac >/dev/null 2>&1 && javac -version >/dev/null 2>&1; then
  java_bin="$(dirname "$(command -v javac)")"
elif [ -x /opt/homebrew/opt/openjdk@21/bin/javac ]; then
  java_bin=/opt/homebrew/opt/openjdk@21/bin
else
  echo "motion-parity: no JDK found (javac)" >&2
  exit 2
fi

echo "motion-parity: writing UiAnimator traces"
RU7100_MOTION_TRACE="$work/trace.json" dotnet test "$root/tests" --nologo -v quiet \
  --filter "FullyQualifiedName~MotionParityTraceTests" >"$work/test.log" 2>&1 || { cat "$work/test.log"; exit 1; }

echo "motion-parity: replaying through MotionCore"
"$java_bin/javac" -Xlint:-options -d "$work/classes" "$root/android/Java/MotionCore.java" "$root/scripts/motion-parity/MotionParityReplay.java"
"$java_bin/java" -cp "$work/classes" org.dudi.direct.ui.MotionParityReplay "$work/trace.json"
