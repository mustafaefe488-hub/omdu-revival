#!/bin/sh
# Builds build/X3DAudio1_7.dll (x64, static runtime) with the mingw-w64 cross compiler.
set -e
cd "$(dirname "$0")"
CC=${CC:-x86_64-w64-mingw32-gcc}
CXX=${CXX:-x86_64-w64-mingw32-g++}
OUT=build
mkdir -p $OUT/obj
MH=third_party/minhook
CFLAGS="-O2 -D__USE_MINGW_ANSI_STDIO=1 -Wall -I$MH/include -I$MH/src -DWIN32_LEAN_AND_MEAN"
for f in $MH/src/buffer.c $MH/src/hook.c $MH/src/trampoline.c $MH/src/hde/hde64.c; do
  $CC $CFLAGS -c $f -o $OUT/obj/$(basename $f .c).o
done
for f in src/*.cpp; do
  $CXX -std=c++17 -O2 -D__USE_MINGW_ANSI_STDIO=1 -Wall -Wextra -Wno-unused-parameter -Wno-missing-field-initializers -I$MH/include -c $f -o $OUT/obj/$(basename $f .cpp).o
done
rm -f $OUT/obj/test_*.o
# Link once with symbols and a linker map (build/X3DAudio1_7.sym.dll, build/hook.map: for crash analysis),
# then ship a stripped copy of that exact image (same code layout, so map RVAs apply to the release DLL).
$CXX -shared -o $OUT/X3DAudio1_7.sym.dll $OUT/obj/*.o src/exports.def \
  -static -static-libgcc -static-libstdc++ -Wl,--enable-stdcall-fixup -Wl,-Map=$OUT/hook.map \
  -lwininet -lkernel32 -luser32
x86_64-w64-mingw32-strip --strip-all -o $OUT/X3DAudio1_7.dll $OUT/X3DAudio1_7.sym.dll
# The installer (omdu-installer/build.sh) ships only the files listed here, never the .sym.dll.
printf 'X3DAudio1_7.dll\n' > $OUT/install-files.txt
x86_64-w64-mingw32-objdump -p $OUT/X3DAudio1_7.dll | grep -E "DLL Name|^\s+\[" | head -40
ls -la $OUT/X3DAudio1_7.dll
