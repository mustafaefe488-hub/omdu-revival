#!/usr/bin/env bash
# Generates the game-derived sources this repo does not ship, from YOUR OWN copy of Orcs Must Die! Unchained:
#   omdu-server/Protocol/      the menu's network message classes (namespace NetworkProtocols)
#   omdu-tests/ClientSrc/      the menu classes the simulated test client runs (see clientsrc-manifest.txt)
# Both are decompiled from the game's Assembly-CSharp.dll with ILSpy, then local-changes.patch adds our few edits.
#
# Usage: tools/game-code/extract.sh "<game folder>"
#   e.g. tools/game-code/extract.sh "/c/Program Files (x86)/Steam/steamapps/common/OrcsMustDieUnchained"   (Git Bash)
# Needs: .NET 8 SDK, git (for git apply). Installs ilspycmd 8.2.0.7535 as a local dotnet tool if it is missing.
set -euo pipefail

HERE="$(cd "$(dirname "$0")" && pwd)"
ROOT="$(cd "$HERE/../.." && pwd)"
GAME="${1:?usage: extract.sh <OrcsMustDieUnchained folder>}"
DLL="$GAME/Dashboard/Bin/SpitfireDashboard_Data/Managed/Assembly-CSharp.dll"
[ -f "$DLL" ] || { echo "not found: $DLL" >&2; exit 1; }

ILSPY_VERSION=8.2.0.7535
ILSPY="$(command -v ilspycmd || true)"
if [ -z "$ILSPY" ]; then
  TOOLDIR="$ROOT/.tools"
  [ -x "$TOOLDIR/ilspycmd" ] || [ -x "$TOOLDIR/ilspycmd.exe" ] || dotnet tool install ilspycmd --version "$ILSPY_VERSION" --tool-path "$TOOLDIR"
  ILSPY="$TOOLDIR/ilspycmd"
fi
export DOTNET_ROLL_FORWARD=Major   # ilspycmd 8.2 targets .NET 6; run it on the installed .NET 8

OUT="$(mktemp -d)"
trap 'rm -rf "$OUT"' EXIT
echo "decompiling $DLL ..."
"$ILSPY" -p -o "$OUT" "$DLL" >/dev/null

rm -rf "$ROOT/omdu-server/Protocol" "$ROOT/omdu-tests/ClientSrc"
mkdir -p "$ROOT/omdu-server/Protocol"
cp "$OUT"/NetworkProtocols/*.cs "$ROOT/omdu-server/Protocol/"

while read -r src dst; do
  [ -n "$src" ] || continue
  mkdir -p "$ROOT/omdu-tests/ClientSrc/$(dirname "$dst")"
  cp "$OUT/$src" "$ROOT/omdu-tests/ClientSrc/$dst"
done < "$HERE/clientsrc-manifest.txt"

# ILSpy writes CRLF on Windows; the patch expects LF.
find "$ROOT/omdu-server/Protocol" "$ROOT/omdu-tests/ClientSrc" -name '*.cs' -exec sed -i 's/\r$//' {} +

# An install our installer already patched carries the server's own public key instead of the game's. Put the game's key
# back in the decompiled test client (it is in the patch's context), so the patch applies to patched installs too.
KEY="$(sed -n 's/^-.*<Modulus>\([^<]*\)<.*/\1/p' "$HERE/local-changes.patch" | head -1)"
[ -z "$KEY" ] || sed -i "s|<Modulus>[^<]*<|<Modulus>$KEY<|" "$ROOT/omdu-tests/ClientSrc/RDBSocket.cs"

(cd "$ROOT" && git apply -p1 "$HERE/local-changes.patch")
echo "done: $(ls "$ROOT/omdu-server/Protocol" | wc -l) protocol files, $(find "$ROOT/omdu-tests/ClientSrc" -name '*.cs' | wc -l) test client files"
