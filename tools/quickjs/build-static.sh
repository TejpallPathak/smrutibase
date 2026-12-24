#!/bin/sh
# Compiles the QuickJS-ng amalgamation (tools/get-quickjs.mjs, through tools/quickjs/engine.c, which adds the helpers
# that need the engine's internals) and tools/quickjs/glue.c into one static library,
# to link the JavaScript engine into Native AOT programs (src/SmrutiBase.Jsvm/build/SmrutiBase.Jsvm.targets).
# The flags follow QuickJS-ng's own CMake build (C11 with GNU extensions, unsigned char, hidden symbols,
# QUICKJS_NG_BUILD), at -O2 as SQLite's build. Its C library part (quickjs-libc: files, processes, timers) is left out.
# Usage: tools/quickjs/build-static.sh <dir with quickjs-amalgam.c and quickjs.h> <output .a>
#        CC, AR and CFLAGS are optional (tools/build-quickjs.mjs sets CFLAGS to the macOS target, for example).
set -eu
src=$1
out=$2
here=$(cd "$(dirname "$0")" && pwd)
cc=${CC:-$(command -v cc || command -v clang || command -v gcc)}
ar=${AR:-$(command -v ar || command -v llvm-ar)}
flags="-std=gnu11 -O2 -fPIC -DNDEBUG -DQUICKJS_NG_BUILD -funsigned-char -fvisibility=hidden"
tmp=$(mktemp -d)
# shellcheck disable=SC2086 # $flags and $CFLAGS are lists of flags
"$cc" $flags ${CFLAGS:-} -I"$src" -c "$here/engine.c" -o "$tmp/quickjs.o"
# shellcheck disable=SC2086
"$cc" $flags ${CFLAGS:-} -I"$src" -c "$here/glue.c" -o "$tmp/glue.o"
mkdir -p "$(dirname "$out")"
rm -f "$out"
"$ar" rcs "$out" "$tmp/quickjs.o" "$tmp/glue.o"
rm -rf "$tmp"
version=$(sed -n -E "s/^#define QJS_VERSION_(MAJOR|MINOR|PATCH) +([0-9]+).*/\2/p" "$src/quickjs.h" | tr "\n" "." | sed "s/\.$//")
echo "QuickJS-ng $version -> $out ($("$cc" --version | head -1))"
