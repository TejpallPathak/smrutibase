#!/bin/sh
# Builds SmrutiBase for Linux as releases ship it: one file with SQLite and QuickJS-ng linked in, compiled inside a
# container that sets the C library it needs (CLAUDE.md section 5). The matrix's distro jobs and the release workflow
# both call it, so a release ships what the matrix tested.
#
#   almalinux:8                                   glibc 2.28: linux-x64, linux-arm64 (on an arm64 host)
#   mcr.microsoft.com/dotnet/sdk:11.0-alpine-aot  musl: linux-musl-x64
#
# Run it from the repo root, with the repo mounted at /src:
#   docker run --rm -v "$PWD:/src" almalinux:8 sh /src/tools/release/build-linux.sh server linux-x64 out/alma8 \
#     [--sqlite-out=out/static-sqlite] [--jsvm=out/jsvm-alma8] [--version=0.1.0]
#   docker run --rm -v "$PWD:/src" almalinux:8 sh /src/tools/release/build-linux.sh sample linux-x64 artifacts/custom-server-linux-x64
#
# server  publishes src/SmrutiBase.Server into <out>. --sqlite-out keeps the static SQLite library as
#         <dir>/<rid>/libe_sqlite3.a (for `dotnet pack -p:SqliteStaticLibs=<dir>`), --jsvm also publishes the QuickJS-ng
#         binding checks (tests/jsvm) into that folder, --version sets the program's version (`smrutibase --version`).
# sample  publishes samples/custom-server from the package in its packages/ folder into <out>, as a developer would.
#
# Paths are relative to the repo. The server needs the SQLite and QuickJS-ng sources (`node tools/get-sqlite.mjs`,
# `node tools/get-quickjs.mjs`) and the embedded admin UI (`tools/embed-admin.mjs`). Any trim or AOT warning fails the
# build. Each publish log is kept beside its output folder as <out>-publish.log.
set -eu

src=/src
mode=${1:?usage: build-linux.sh server|sample <rid> <out> [options]}
rid=${2:?missing the runtime id}
out=$src/${3:?missing the output folder}
shift 3
sqlite_out=""; jsvm=""; version=""
for a in "$@"; do
  case "$a" in
    --sqlite-out=*) sqlite_out=$src/${a#*=} ;;
    --jsvm=*) jsvm=$src/${a#*=} ;;
    --version=*) version=${a#*=} ;;
    *) echo "build-linux.sh: unknown option $a" >&2; exit 2 ;;
  esac
done

# The toolchain: AlmaLinux 8 gets clang, lld and the .NET SDK here; the Alpine image is the .NET SDK's AOT image.
if [ -f /etc/almalinux-release ]; then
  dnf -y -q install clang lld binutils zlib-devel libicu openssl-libs krb5-libs tar gzip findutils which > /dev/null
  curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
  bash /tmp/dotnet-install.sh --channel 11.0 --install-dir /opt/dotnet > /dev/null
  dotnet=/opt/dotnet/dotnet; cc=clang; link="-p:LinkerFlavor=lld"
elif [ -f /etc/alpine-release ]; then
  dotnet=dotnet; cc=cc; link=""
else
  echo "build-linux.sh: run it in almalinux:8 or mcr.microsoft.com/dotnet/sdk:11.0-alpine-aot" >&2
  exit 2
fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

# dotnet publish into $2 with the log beside it; fails on an error or on any IL or AOT warning.
publish() {
  name=$1; dir=$2; shift 2
  log=$dir-publish.log
  mkdir -p "$(dirname "$dir")"
  if ! "$dotnet" publish "$@" -c Release -r "$rid" $link -o "$dir" > "$log" 2>&1; then
    cat "$log"
    echo "::error::$name: the publish failed ($rid)"
    exit 1
  fi
  if grep -E "warning (IL|AOT)[0-9]+" "$log"; then
    echo "::error::$name: trim/AOT warnings ($rid)"
    exit 1
  fi
}

case "$mode" in
  server)
    mkdir -p /tmp/sqlite /tmp/quickjs
    CC=$cc sh "$src/tools/sqlite/build-static.sh" "$src/tools/bin/sqlite" /tmp/sqlite/libe_sqlite3.a
    CC=$cc sh "$src/tools/quickjs/build-static.sh" "$src/tools/bin/quickjs/src" /tmp/quickjs/libquickjs.a
    if [ -n "$sqlite_out" ]; then
      mkdir -p "$sqlite_out/$rid"
      cp /tmp/sqlite/libe_sqlite3.a "$sqlite_out/$rid/libe_sqlite3.a"
    fi
    # A copy of the projects, so the host's obj and bin folders (another OS, another runtime id) stay out of the build.
    rm -rf /tmp/p
    mkdir -p /tmp/p/src /tmp/p/tests
    cp -r "$src/src/SmrutiBase" "$src/src/SmrutiBase.Jsvm" "$src/src/SmrutiBase.Server" /tmp/p/src/
    cp -r "$src/tests/jsvm" /tmp/p/tests/
    set -- -p:SqliteStaticLib=/tmp/sqlite/libe_sqlite3.a -p:QuickJsStaticLib=/tmp/quickjs/libquickjs.a
    if [ -n "$version" ]; then set -- "$@" "-p:Version=$version"; fi
    publish server "$out" /tmp/p/src/SmrutiBase.Server "$@"
    if [ -n "$jsvm" ]; then publish jsvm "$jsvm" /tmp/p/tests/jsvm -p:QuickJsStaticLib=/tmp/quickjs/libquickjs.a; fi
    ;;
  sample)
    cd "$src/samples/custom-server"
    publish sample "$out" --packages /tmp/packages
    ;;
  *)
    echo "build-linux.sh: the mode is server or sample, not $mode" >&2
    exit 2
    ;;
esac
