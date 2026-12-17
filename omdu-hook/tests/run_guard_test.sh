#!/bin/sh
# Builds tests/test_guard.cpp + src/guard.cpp + src/log.cpp as a DLL and runs it under wine.
set -e
cd "$(dirname "$0")/.."
T=$(mktemp -d)
F="-std=c++17 -O2 -D__USE_MINGW_ANSI_STDIO=1 -static -static-libgcc -static-libstdc++"
x86_64-w64-mingw32-g++ $F -shared -o $T/test_guard.dll tests/test_guard.cpp src/guard.cpp src/log.cpp src/ue3.cpp src/scan.cpp -Wl,--out-implib,$T/libtg.a
printf '#include <windows.h>\nextern "C" __declspec(dllimport) int RunGuardTests();\nint main(){return RunGuardTests();}\n' > $T/m.cpp
x86_64-w64-mingw32-g++ $F -o $T/test_guard.exe $T/m.cpp $T/libtg.a
export WINEDEBUG=-all WINEPREFIX=$T/prefix
(cd $T && /usr/lib/wine/wine64 test_guard.exe); rc=$?
echo "== log"; cat $T/omdu_hook.log 2>/dev/null | head -20
exit $rc
