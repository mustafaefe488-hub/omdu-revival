#!/usr/bin/env bash
# Builds the Windows release of the OMDU private server: tests, server, installer, zip + Turkish README.
#
#   ./build.sh                 full build into ../release/
#   RELEASE_DIR=/tmp/r ./build.sh
#   SKIP_TESTS=1 ./build.sh
#   NO_HOOK=1 ./build.sh       ship without the game-side hook DLL
#   SERVER_REF=HEAD ./build.sh build the server from a git commit instead of the working tree
#
# Inputs (re-run this script whenever any of them changes):
#   SERVER_SRC  ../omdu-server                    (copied to a temp dir first, so other builds there are not disturbed)
#   HOOK_BUILD  ../omdu-hook/build            (*.dll there are embedded and installed into Binaries\Win64;
#                                                  if HOOK_BUILD/install-files.txt exists, only the names listed in it)
# Output: OMDU-Kurulum.zip (OMDU-Kurulum.exe + Kurulum.txt), Kurulum.txt, SHA256SUMS.txt
set -euo pipefail

HERE="$(cd "$(dirname "$0")" && pwd)"
SERVER_SRC="${SERVER_SRC:-$HERE/../omdu-server}"
HOOK_BUILD="${HOOK_BUILD:-$HERE/../omdu-hook/build}"
RELEASE_DIR="${RELEASE_DIR:-$HERE/../release}"
WORK="$(mktemp -d /tmp/omdu-build.XXXXXX)"
trap 'rm -rf "$WORK"' EXIT
PAYLOAD="$WORK/payload"
mkdir -p "$PAYLOAD/hook" "$WORK/out"

echo "== 1/5 unit tests"
if [[ "${SKIP_TESTS:-0}" != "1" ]]; then
  dotnet test "$HERE/tests/OmduSetup.Tests/OmduSetup.Tests.csproj" -v q --nologo
fi

echo "== 2/5 server (win-x64, self-contained, single file)"
# SERVER_REF=working (default): the current working tree, falling back to the last git commit if it does not compile
# (other people may be mid-edit). SERVER_REF=<git ref>: build exactly that commit.
SERVER_REF="${SERVER_REF:-working}"
build_server() {  # $1 = source dir
  local csproj; csproj="$(ls "$1"/*.csproj | head -1)"
  rm -rf "$WORK/server-out"
  dotnet publish "$csproj" -c Release -r win-x64 --self-contained true \
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:DebugType=none -p:AssemblyName=OmduServer -o "$WORK/server-out" --nologo -v q 2>&1 | grep -v "warning" || true
  [[ -f "$WORK/server-out/OmduServer.exe" ]]
}
export_ref() {  # $1 = git ref, $2 = dest
  mkdir -p "$2"; git -C "$SERVER_SRC" archive "$1" | tar -C "$2" -xf -
}
SERVER_USED=""
if [[ "$SERVER_REF" == "working" ]]; then
  mkdir -p "$WORK/server-src"
  tar -C "$SERVER_SRC" --exclude=./bin --exclude=./obj --exclude=./.git --exclude='./*.log' --exclude=./accounts --exclude=./server_key.xml -cf - . | tar -C "$WORK/server-src" -xf -
  if build_server "$WORK/server-src"; then
    SERVER_USED="working tree of $SERVER_SRC (on top of $(git -C "$SERVER_SRC" rev-parse --short HEAD 2>/dev/null || echo '?'))"
  else
    echo "  WARNING: server working tree does not compile; falling back to git HEAD"
    export_ref HEAD "$WORK/server-head"
    build_server "$WORK/server-head" || { echo "server build failed"; exit 1; }
    SERVER_USED="git HEAD $(git -C "$SERVER_SRC" rev-parse --short HEAD) of $SERVER_SRC (WORKING TREE DID NOT COMPILE)"
  fi
else
  export_ref "$SERVER_REF" "$WORK/server-ref"
  build_server "$WORK/server-ref" || { echo "server build failed"; exit 1; }
  SERVER_USED="git $SERVER_REF $(git -C "$SERVER_SRC" rev-parse --short "$SERVER_REF") of $SERVER_SRC"
fi
echo "  server: $SERVER_USED"
cp "$WORK/server-out/OmduServer.exe" "$PAYLOAD/OmduServer.exe"
# Data files the server may want next to its exe (json/xml shipped in the project root, not code).
for f in "$WORK"/server-out/*; do
  [[ "$(basename "$f")" == OmduServer.exe ]] || echo "  note: server publish also produced $(basename "$f") (not shipped)"
done

echo "== 3/5 hook"
HOOKS=()
if [[ "${NO_HOOK:-0}" == "1" ]]; then
  echo "  NO_HOOK=1: hook skipped"
elif [[ -d "$HOOK_BUILD" ]]; then
  if [[ -f "$HOOK_BUILD/install-files.txt" ]]; then
    while IFS= read -r n; do n="${n%%#*}"; n="$(echo "$n" | tr -d '\r' | xargs)"; [[ -n "$n" ]] && HOOKS+=("$HOOK_BUILD/$n"); done < "$HOOK_BUILD/install-files.txt"
  else
    shopt -s nullglob nocaseglob; HOOKS=("$HOOK_BUILD"/*.dll); shopt -u nullglob nocaseglob
  fi
fi
if (( ${#HOOKS[@]} )); then
  for h in "${HOOKS[@]}"; do
    [[ -f "$h" ]] || { echo "missing hook file $h"; exit 1; }
    # DLLs must be 64-bit PE files (the game is Binaries\Win64).
    [[ "${h,,}" == *.dll ]] && python3 - "$h" <<'PY'
import struct,sys
b=open(sys.argv[1],'rb').read()
assert b[:2]==b'MZ', 'not a PE file'
pe=struct.unpack_from('<I',b,0x3c)[0]
assert b[pe:pe+4]==b'PE\0\0', 'bad PE header'
m=struct.unpack_from('<H',b,pe+4)[0]
assert m==0x8664, 'hook DLL is not x64 (machine %#x)'%m
PY
    cp "$h" "$PAYLOAD/hook/"; echo "  hook: $(basename "$h")"
  done
else
  echo "  no hook DLL found in $HOOK_BUILD (installer will set up menu + server only)"
fi

echo "== 4/5 installer"
dotnet publish "$HERE/src/OmduSetup/OmduSetup.csproj" -c Release -r win-x64 --self-contained true \
  -p:PayloadDir="$PAYLOAD" -o "$WORK/setup-out" --nologo -v q
cp "$WORK/setup-out/OMDU.exe" "$WORK/out/OMDU-Kurulum.exe"
# README: UTF-8 with BOM and CRLF so Notepad on any Windows shows Turkish characters correctly.
python3 - "$HERE/docs/Kurulum.txt" "$WORK/out/Kurulum.txt" <<'PY'
import sys
t=open(sys.argv[1],encoding='utf-8').read().replace('\r\n','\n').replace('\n','\r\n')
open(sys.argv[2],'wb').write(b'\xef\xbb\xbf'+t.encode('utf-8'))
PY
python3 - "$WORK/out/OMDU-Kurulum.exe" "$PAYLOAD" <<'PY'
import sys,os
b=open(sys.argv[1],'rb').read()
assert b[:2]==b'MZ'
print("  OMDU-Kurulum.exe %.1f MB" % (len(b)/1e6))
PY

echo "== 5/5 release -> $RELEASE_DIR/"
(cd "$WORK/out" && zip -q -9 OMDU-Kurulum.zip OMDU-Kurulum.exe Kurulum.txt)
{
  cd "$WORK/out"
  sha256sum OMDU-Kurulum.zip OMDU-Kurulum.exe Kurulum.txt
  cd "$PAYLOAD"; find . -type f | sort | sed 's|^\./||' | while read -r f; do sha256sum "$f" | sed 's|  |  payload/|'; done
  echo "# built $(date -u +%Y-%m-%dT%H:%M:%SZ)"
  echo "# server: $SERVER_USED"
  echo "# hook: $( (( ${#HOOKS[@]} )) && printf '%s ' "${HOOKS[@]}" || echo "none (no DLL in $HOOK_BUILD)")"
} > "$WORK/out/SHA256SUMS.txt"
mkdir -p "$RELEASE_DIR/"
for f in OMDU-Kurulum.zip Kurulum.txt SHA256SUMS.txt; do cp "$WORK/out/$f" "$RELEASE_DIR/"; done
# Network mount: re-read after a pause and compare.
sleep 10
for f in OMDU-Kurulum.zip Kurulum.txt SHA256SUMS.txt; do
  a="$(sha256sum < "$WORK/out/$f")"; b="$(sha256sum < "$RELEASE_DIR/$f")"
  [[ "$a" == "$b" ]] || { echo "VERIFY FAILED for $RELEASE_DIR/$f"; exit 1; }
done
ls -la "$RELEASE_DIR/"
echo "done"
