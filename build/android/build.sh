#!/usr/bin/env bash
# Builds the Android app inside the toolchain image (see Dockerfile next to this script).
# Usage (from the repo root): build/android/build.sh [Debug|Release]
#   Debug   -> out/apk/app.soapcast-Signed.apk
#   Release -> out/apk-release/app.soapcast-Signed.apk  (trimmed)
# Signing: with no setup the APK gets the debug key made inside the toolchain image (it never leaves this machine).
# To sign with your own release key, put it at ./release.keystore (git-ignored) and set
# SOAPCAST_KEY_ALIAS, SOAPCAST_STORE_PASS and SOAPCAST_KEY_PASS.
set -euo pipefail
CONFIG="${1:-Debug}"
IMAGE="${SOAPCAST_BUILD_IMAGE:-soapcast-android-build}"
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
SRC="$ROOT"
command -v cygpath >/dev/null 2>&1 && SRC="$(cygpath -w "$ROOT")"
if ! docker image inspect "$IMAGE" >/dev/null 2>&1; then
  docker build -t "$IMAGE" "$ROOT/build/android"
fi
if [ "$CONFIG" = Release ]; then
  # from scratch: an incremental Release build can package mismatched assemblies that abort at launch
  CMD="rm -rf src/Soapcast/obj/Release src/Soapcast/bin/Release src/Soapcast.Core/obj src/Soapcast.Core/bin out/apk-release && dotnet publish src/Soapcast/Soapcast.csproj -c Release -f net11.0-android -r android-arm64 -o out/apk-release -p:TrimmerSingleWarn=false -p:SuppressTrimAnalysisWarnings=false"
  APK=out/apk-release/app.soapcast-Signed.apk
else
  CMD="dotnet build src/Soapcast/Soapcast.csproj -c Debug -o out/apk"
  APK=out/apk/app.soapcast-Signed.apk
fi
SIGN=""
if [ -f "$ROOT/release.keystore" ]; then
  : "${SOAPCAST_KEY_ALIAS:?set SOAPCAST_KEY_ALIAS for release.keystore}"
  : "${SOAPCAST_STORE_PASS:?set SOAPCAST_STORE_PASS}" "${SOAPCAST_KEY_PASS:?set SOAPCAST_KEY_PASS}"
  SIGN="-p:AndroidKeyStore=true -p:AndroidSigningKeyStore=/src/release.keystore -p:AndroidSigningKeyAlias=$SOAPCAST_KEY_ALIAS -p:AndroidSigningStorePass=env:SOAPCAST_STORE_PASS -p:AndroidSigningKeyPass=env:SOAPCAST_KEY_PASS"
fi
LOG="out/build-$CONFIG.log"
# Release fails on trim warnings outside System.Reactive (a transitive dependency with about 1200 known ones), and
# when R8 has dropped the Java classes libVLC calls over JNI (a black picture at runtime, with no build error).
MSYS_NO_PATHCONV=1 docker run --rm \
  -v "$SRC:/src" \
  -v soapcast-nuget:/root/.nuget/packages \
  -e SOAPCAST_STORE_PASS -e SOAPCAST_KEY_PASS \
  "$IMAGE" \
  bash -c "cd /src && mkdir -p out && { $CMD $SIGN -p:AndroidSdkDirectory=\$ANDROID_HOME -p:JavaSdkDirectory=\$JAVA_HOME > $LOG 2>&1; rc=\$?; }
    grep -iE 'error|warning' $LOG | grep -v 'warning NU' | grep -v '/_/Rx.NET/' | sed -E 's/ \[[^]]*\]\$//' | sort -u
    grep -E -- '->|Build succeeded|Time Elapsed' $LOG | tail -5
    [ \$rc -eq 0 ] || { echo \"build failed (exit \$rc), full log: $LOG\"; exit \$rc; }
    if [ $CONFIG = Release ]; then
      if grep 'warning IL' $LOG | grep -qv '/_/Rx.NET/'; then echo 'FAIL: trim warnings (IL...) above'; exit 1; fi
      # AndroidUtil is only kept by proguard.cfg's rule; the AWindow name survives even without it.
      for c in AWindow utils/AndroidUtil; do
        unzip -p $APK 'classes*.dex' | grep -aq \"Lorg/videolan/libvlc/\$c;\" || { echo \"FAIL: org.videolan.libvlc \$c missing from the dex (proguard.cfg keep rule)\"; exit 1; }
      done
      echo \"checks: no new trim warnings (\$(grep 'warning IL' $LOG | sort -u | wc -l) known in System.Reactive), libVLC Java classes present\"
    fi"
