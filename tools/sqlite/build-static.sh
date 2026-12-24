#!/bin/sh
# Compiles the SQLite amalgamation (from tools/get-sqlite.mjs) into a static library, to link SQLite
# into the Native AOT binary: dotnet publish ... -p:SqliteStaticLib=<the .a this writes>
# The binary is then one file, and needs no libe_sqlite3.so (the NuGet build of it needs glibc 2.33+).
# Compile options come from tools/sqlite/options.txt: the ones the NuGet package's e_sqlite3 reports
# in PRAGMA compile_options, so SQL behaviour matches the default build.
# Usage: tools/sqlite/build-static.sh <dir with sqlite3.c and sqlite3.h> <output .a>   (CC, AR optional)
set -eu
src=$1
out=$2
here=$(cd "$(dirname "$0")" && pwd)
cc=${CC:-$(command -v cc || command -v clang || command -v gcc)}
ar=${AR:-$(command -v ar || command -v llvm-ar)}
defines=$(tr -d '\r' < "$here/options.txt" | sed '/^$/d; s/^/-D/' | tr '\n' ' ')
tmp=$(mktemp -d)
# shellcheck disable=SC2086 # $defines is a list of flags
"$cc" -O2 -fPIC -DNDEBUG $defines -c "$src/sqlite3.c" -o "$tmp/sqlite3.o"
"$cc" -O2 -fPIC -I"$src" -c "$here/cipher-stubs.c" -o "$tmp/cipher-stubs.o"
mkdir -p "$(dirname "$out")"
rm -f "$out"
"$ar" rcs "$out" "$tmp/sqlite3.o" "$tmp/cipher-stubs.o"
rm -rf "$tmp"
echo "SQLite $(sed -n 's/^#define SQLITE_VERSION  *"\(.*\)"/\1/p' "$src/sqlite3.h") -> $out ($("$cc" --version | head -1))"
