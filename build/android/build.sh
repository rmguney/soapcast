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
  CMD="rm -rf src/Soapcast/obj/Release src/Soapcast/bin/Release src/Soapcast.Core/obj src/Soapcast.Core/bin out/apk-release && dotnet publish src/Soapcast/Soapcast.csproj -c Release -f net11.0-android -r android-arm64 -o out/apk-release"
else
  CMD="dotnet build src/Soapcast/Soapcast.csproj -c Debug -o out/apk"
fi
SIGN=""
if [ -f "$ROOT/release.keystore" ]; then
  : "${SOAPCAST_KEY_ALIAS:?set SOAPCAST_KEY_ALIAS for release.keystore}"
  : "${SOAPCAST_STORE_PASS:?set SOAPCAST_STORE_PASS}" "${SOAPCAST_KEY_PASS:?set SOAPCAST_KEY_PASS}"
  SIGN="-p:AndroidKeyStore=true -p:AndroidSigningKeyStore=/src/release.keystore -p:AndroidSigningKeyAlias=$SOAPCAST_KEY_ALIAS -p:AndroidSigningStorePass=env:SOAPCAST_STORE_PASS -p:AndroidSigningKeyPass=env:SOAPCAST_KEY_PASS"
fi
MSYS_NO_PATHCONV=1 docker run --rm \
  -v "$SRC:/src" \
  -v soapcast-nuget:/root/.nuget/packages \
  -e SOAPCAST_STORE_PASS -e SOAPCAST_KEY_PASS \
  "$IMAGE" \
  bash -c "set -o pipefail; cd /src && $CMD $SIGN -p:AndroidSdkDirectory=\$ANDROID_HOME -p:JavaSdkDirectory=\$JAVA_HOME 2>&1 | grep -E 'error|warning CS|Warn|->|Build succeeded|Time Elapsed' | grep -v 'warning NU' | tail -60"
