#!/usr/bin/env bash
# Release smoke check on the connected Android device:
#   install the APK (app data kept), open the home screen with the self-check, the remote screen (for a TV at
#   127.0.0.1, which fails to connect), the cast sheet and the phone's player with a test tone served from this PC
#   over `adb reverse`; then look for crashes.
# No TV is contacted beyond the self-check's discovery, and nothing is cast.
# Usage (repo root): tests/smoke.sh [APK]          ANDROID_SERIAL picks the device when several are connected.
# Needs: adb, Python 3. The device screen must be on and unlocked. Exit 0 = all PASS.
set -uo pipefail
APK="${1:-out/apk-release/app.soapcast-Signed.apk}"
PKG=app.soapcast
PORT=18093
WORK="$(mktemp -d)"
fail=0
# Git Bash would rewrite device paths such as /sdcard/... in adb's arguments.
adb() { MSYS_NO_PATHCONV=1 command adb "$@"; }
PY=""
for c in python3 python; do
  p=$(command -v "$c") && "$p" -c 'import sys; sys.exit(sys.version_info[0] != 3)' 2>/dev/null && { PY=$p; break; }
done
pass() { echo "PASS  $*"; }
bad() { echo "FAIL  $*"; fail=1; }

dump() { adb shell input keyevent KEYCODE_WAKEUP; adb shell uiautomator dump /sdcard/window_dump.xml >/dev/null 2>&1; adb exec-out cat /sdcard/window_dump.xml; }
has_text() { dump | grep -qE "text=\"$1[^>]*package=\"$PKG\""; }
# Other apps may be in use on the device: tap only Soapcast's own elements, and only while Soapcast is in front.
tap_text() {
  local b x1 y1 x2 y2
  b=$(dump | grep -oE "text=\"$1\"[^>]*package=\"$PKG\"[^>]*bounds=\"\[[0-9]+,[0-9]+\]\[[0-9]+,[0-9]+\]\"" | head -1 | grep -oE '\[[0-9]+,[0-9]+\]\[[0-9]+,[0-9]+\]')
  [ -n "$b" ] || return 1
  resumed | grep -q "$PKG/" || return 1
  read -r x1 y1 x2 y2 <<<"$(echo "$b" | tr -c '0-9' ' ')"
  adb shell input tap $(((x1 + x2) / 2)) $(((y1 + y2) / 2))
}
wait_log() {
  local i
  for ((i = 0; i < $2; i++)); do adb logcat -d -s soapcast | grep -qE "$1" && return 0; sleep 1; done
  return 1
}
resumed() { adb shell dumpsys activity activities | grep -m1 -E 'mResumedActivity|topResumedActivity'; }
cleanup() {
  adb reverse --remove "tcp:$PORT" >/dev/null 2>&1
  adb shell rm -f /sdcard/window_dump.xml
  [ -n "${SERVER:-}" ] && kill "$SERVER" 2>/dev/null
  rm -rf "$WORK"
}
trap cleanup EXIT

adb get-state >/dev/null 2>&1 || { echo "no device"; exit 2; }
[ -f "$APK" ] || { echo "no APK at $APK (build/android/build.sh Release)"; exit 2; }
[ -n "$PY" ] || { echo "python 3 not found"; exit 2; }

echo "== install"
APK_ARG="$APK"
command -v cygpath >/dev/null 2>&1 && APK_ARG="$(cygpath -w "$APK")"
adb install -r "$APK_ARG" 2>&1 | tail -1 | tee "$WORK/install.txt"
grep -q '^Success' "$WORK/install.txt" || { echo "install failed"; exit 2; }
adb shell input keyevent KEYCODE_WAKEUP
adb logcat -c
MAIN=$(adb shell cmd package resolve-activity --brief -a android.intent.action.MAIN -c android.intent.category.LAUNCHER "$PKG" | tr -d '\r' | tail -1)
[[ "$MAIN" == "$PKG/"* ]] || { echo "launcher activity not found: $MAIN"; exit 2; }

echo "== home + self-check"
adb shell am start -W -n "$MAIN" --ez selfcheck true >/dev/null
if wait_log 'self-check: done' 90; then pass "self-check finished"; else bad "self-check did not finish in 90 s"; fi
adb logcat -d -s soapcast | grep -oE 'self-check: (PASS|WARN|FAIL|INFO) .*' | sed 's/^self-check: /      /'
has_text "Close" && pass "self-check dialog shown" || bad "self-check dialog not on screen"
adb shell input keyevent KEYCODE_BACK
has_text "Your TVs" && pass "home shown" || bad "home not on screen"

echo "== remote screen"
if tap_text "Add a TV" && sleep 1 && tap_text "Roku"; then
  sleep 1
  adb shell input text 127.0.0.1
  tap_text "Connect"
  sleep 3
  resumed | grep -q RemoteActivity && pass "remote screen open" || bad "remote screen not in front: $(resumed)"
  adb shell input keyevent KEYCODE_BACK
  sleep 1
  resumed | grep -q RemoteActivity && adb shell input keyevent KEYCODE_BACK
else
  bad "no Add a TV → Roku"
fi

echo "== player (local test tone)"
"$PY" - "$WORK/tone.wav" <<'EOF'
import math, struct, sys, wave
with wave.open(sys.argv[1], "wb") as w:
    w.setnchannels(1); w.setsampwidth(2); w.setframerate(8000)
    w.writeframes(b"".join(struct.pack("<h", int(8000 * math.sin(2 * math.pi * 440 * i / 8000))) for i in range(8000 * 20)))
EOF
"$PY" -m http.server "$PORT" --bind 127.0.0.1 --directory "$WORK" >/dev/null 2>&1 &
SERVER=$!
adb reverse "tcp:$PORT" "tcp:$PORT" >/dev/null
sleep 1
SHEET=$(adb shell cmd package resolve-activity --brief -a android.intent.action.VIEW -t video/mp4 -d "http://127.0.0.1:$PORT/tone.wav" "$PKG" | tr -d '\r' | tail -1)
[[ "$SHEET" == "$PKG/"* ]] || { echo "cast sheet not found: $SHEET"; exit 2; }
adb shell am start -W -n "$SHEET" -a android.intent.action.VIEW -t video/mp4 -d "http://127.0.0.1:$PORT/tone.wav" >/dev/null
if wait_log 'tracks:' 40; then pass "test stream probed"; else bad "test stream not probed in 40 s"; fi
sleep 2
has_text "This phone" && pass "cast sheet shown" || bad "cast sheet not on screen"
if tap_text "This phone"; then
  sleep 8
  resumed | grep -q PlayerActivity && pass "player open" || bad "player not in front: $(resumed)"
  adb shell input keyevent KEYCODE_BACK
  sleep 2
else
  bad "no This phone tile"
fi

echo "== crashes"
adb shell pidof "$PKG" >/dev/null && pass "app still running" || bad "app process gone"
if adb logcat -d -b crash | grep -q "Process: $PKG"; then bad "Android crash:"; adb logcat -d -b crash | grep -A15 "Process: $PKG" | head -30; else pass "no Android crash"; fi
if adb logcat -d | grep -E 'mono-rt|FATAL UNHANDLED|soapcast.*(crash|unobserved task exception):' | grep -q .; then
  bad "runtime errors:"; adb logcat -d | grep -E 'mono-rt|FATAL UNHANDLED|soapcast.*(crash|unobserved task exception):' | head -20
else
  pass "no runtime errors"
fi

echo
[ $fail -eq 0 ] && echo "smoke: all PASS" || echo "smoke: FAILED"
exit $fail
